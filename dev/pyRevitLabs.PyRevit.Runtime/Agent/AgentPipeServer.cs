using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Win32.SafeHandles;

using pyRevitLabs.Common;
using pyRevitLabs.NLog;

namespace PyRevitLabs.PyRevit.Runtime.Agent {
    /// <summary>
    /// Newline-delimited JSON server on a named pipe that only the current Windows user can
    /// open. Serves up to <see cref="DefaultMaxConnections"/> clients at once, each on its own
    /// thread; each request line gets exactly one response line.
    /// </summary>
    /// <remarks>
    /// Invariant: the pipe DACL allows the current user and denies network logons. Since
    /// agent requests execute arbitrary code in Revit, this ACL is the access control.
    /// When the host runs at High integrity or above (an elevated Revit), the pipe SACL also
    /// carries a mandatory integrity label at the process's integrity level with NO_WRITE_UP and
    /// NO_READ_UP so unelevated processes of the same user cannot open the pipe.
    /// Denying network logons deliberately refuses SSH sessions too, whose tokens carry the
    /// Network SID; Remote Desktop sessions are interactive logons and are allowed.
    /// Invariant: every instance is created natively with <c>PIPE_REJECT_REMOTE_CLIENTS</c> set, on
    /// both .NET Framework and .NET.
    /// Invariant: a connection that sends no line for <see cref="IdleTimeout"/> is closed, so a
    /// stalled client can't hold a server instance and, with others, lock every other client out.
    /// The timeout covers waiting for a request only, never the time a request takes to run.
    /// Invariant: a request line longer than <see cref="BoundedLineReader.DefaultMaxLineChars"/>
    /// is answered with a <c>request_too_large</c> error without being buffered whole, so a client
    /// can't exhaust Revit's memory.
    /// After <see cref="MaxCreateFailures"/> failed attempts in a row to create the pipe, the
    /// server stops and <see cref="IsListening"/> turns false, instead of retrying forever.
    /// The wait between attempts doubles from half a second up to
    /// <see cref="MaxCreateRetryDelay"/>, so a fault has to last about two minutes to stop it.
    /// Stopping then calls the <c>stoppedListening</c> callback, so the host can stop advertising the pipe.
    /// Invariant: connections only receive and answer requests; the handler (through
    /// <see cref="AgentDispatcher"/>) is the only thing that orders work, so a connection whose
    /// request is still running, for example one its client cancelled, never keeps the next
    /// client from connecting and being answered or refused with <c>revit_busy</c>, as long as
    /// fewer than the connection cap are open; beyond it, a client waits for one to close.
    /// </remarks>
    internal sealed class AgentPipeServer : IDisposable {
        private static readonly Logger logger = LogManager.GetCurrentClassLogger();
        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
        private const int MaxCreateFailures = 10;
        private static readonly TimeSpan FirstCreateRetryDelay = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan MaxCreateRetryDelay = TimeSpan.FromSeconds(30);
        private const int DefaultMaxConnections = 4;

        private readonly string pipeName;
        private readonly Func<string, string> handleLine;
        private readonly Action<AgentPipeServer> stoppedListening;
        private readonly TimeSpan firstCreateRetryDelay;
        private readonly int maxConnections;
        private readonly SemaphoreSlim connectionSlots;
        private readonly CancellationTokenSource stopping = new CancellationTokenSource();
        private readonly object pipeLock = new object();
        private readonly HashSet<NamedPipeServerStream> openPipes = new HashSet<NamedPipeServerStream>();
        private Thread thread;
        private volatile bool listening = true;

        public AgentPipeServer(string pipeName, Func<string, string> handleLine, Action<AgentPipeServer> stoppedListening)
            : this(pipeName, handleLine, stoppedListening, FirstCreateRetryDelay) {
        }

        internal AgentPipeServer(
            string pipeName, Func<string, string> handleLine, Action<AgentPipeServer> stoppedListening, TimeSpan firstCreateRetryDelay,
            int maxConnections = DefaultMaxConnections) {
            this.pipeName = pipeName;
            this.handleLine = handleLine;
            this.stoppedListening = stoppedListening;
            this.firstCreateRetryDelay = firstCreateRetryDelay;
            this.maxConnections = maxConnections;
            connectionSlots = new SemaphoreSlim(maxConnections, maxConnections);
        }

        public bool IsListening => listening;

        public void Start() {
            thread = new Thread(Listen) {
                IsBackground = true,
                Name = "pyRevit Agent Pipe",
            };
            thread.Start();
        }

        public void Dispose() {
            stopping.Cancel();
            lock (pipeLock) {
                foreach (var pipe in openPipes)
                    pipe.Dispose();
                openPipes.Clear();
            }
        }

        private void Listen() {
            var createFailures = 0;
            while (!stopping.IsCancellationRequested) {
                try {
                    connectionSlots.Wait(stopping.Token);
                }
                catch (OperationCanceledException) {
                    return;
                }
                NamedPipeServerStream created;
                try {
                    created = CreateInstance();
                    createFailures = 0;
                }
                catch (Exception ex) {
                    connectionSlots.Release();
                    if (stopping.IsCancellationRequested)
                        return;
                    if (++createFailures >= MaxCreateFailures) {
                        logger.Error("Agent pipe server stopped: could not create pipe '{0}': {1}", pipeName, ex.Message);
                        listening = false;
                        ReportStopped();
                        return;
                    }
                    logger.Warn("Could not create agent pipe: {0}", ex.Message);
                    if (stopping.Token.WaitHandle.WaitOne(CreateRetryDelay(createFailures, firstCreateRetryDelay)))
                        return;
                    continue;
                }
                if (!Track(created)) {
                    Close(created);
                    return;
                }
                try {
                    created.WaitForConnectionAsync(stopping.Token).GetAwaiter().GetResult();
                }
                catch (Exception ex) {
                    Close(created);
                    if (stopping.IsCancellationRequested)
                        return;
                    logger.Warn("Agent pipe error: {0}", ex.Message);
                    Thread.Sleep(500);
                    continue;
                }
                StartServing(created);
            }
        }

        private void StartServing(NamedPipeServerStream pipe) {
            new Thread(() => ServeAndClose(pipe)) {
                IsBackground = true,
                Name = "pyRevit Agent Pipe Connection",
            }.Start();
        }

        private void ServeAndClose(NamedPipeServerStream pipe) {
            try {
                Serve(pipe);
            }
            catch (Exception ex) {
                if (!stopping.IsCancellationRequested)
                    logger.Warn("Agent pipe error: {0}", ex.Message);
            }
            finally {
                Close(pipe);
            }
        }

        private bool Track(NamedPipeServerStream pipe) {
            lock (pipeLock) {
                if (stopping.IsCancellationRequested)
                    return false;
                openPipes.Add(pipe);
                return true;
            }
        }

        private void Close(NamedPipeServerStream pipe) {
            lock (pipeLock) {
                openPipes.Remove(pipe);
                pipe.Dispose();
            }
            connectionSlots.Release();
        }

        private void ReportStopped() {
            try {
                stoppedListening?.Invoke(this);
            }
            catch (Exception ex) {
                logger.Error("Agent pipe server could not report that it stopped: {0}", ex.Message);
            }
        }

        internal static TimeSpan CreateRetryDelay(int failures, TimeSpan firstDelay) {
            var doubled = firstDelay.TotalMilliseconds * Math.Pow(2, failures - 1);
            return TimeSpan.FromMilliseconds(Math.Min(doubled, MaxCreateRetryDelay.TotalMilliseconds));
        }

        private void Serve(NamedPipeServerStream pipe) {
            var reader = new BoundedLineReader(new StreamReader(pipe, Utf8));
            var writer = new StreamWriter(pipe, Utf8) { AutoFlush = true, NewLine = "\n" };
            while (!stopping.IsCancellationRequested) {
                string line;
                try {
                    line = ReadLineUnlessIdle(reader);
                }
                catch (InvalidDataException ex) {
                    logger.Warn("Refusing an agent pipe request: {0}", ex.Message);
                    writer.WriteLine(AgentRequestLine.RefuseOversized(ex.Message));
                    continue;
                }
                if (line == null)
                    return;
                if (!string.IsNullOrWhiteSpace(line))
                    writer.WriteLine(handleLine(line));
            }
        }

        private string ReadLineUnlessIdle(BoundedLineReader reader) {
            var read = reader.ReadLineAsync();
            Task finished;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token)) {
                finished = Task.WhenAny(read, Task.Delay(IdleTimeout, idle.Token)).GetAwaiter().GetResult();
                idle.Cancel();
            }
            if (finished == read)
                return read.GetAwaiter().GetResult();

            read.ContinueWith(abandoned => abandoned.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (!stopping.IsCancellationRequested)
                logger.Debug("Closing an agent pipe connection idle for {0} seconds", IdleTimeout.TotalSeconds);
            return null;
        }

        private NamedPipeServerStream CreateInstance() {
            lock (pipeLock)
                return CreatePipe(firstInstance: openPipes.Count == 0);
        }

        /// <remarks>
        /// Important: the first instance must be created with <c>FILE_FLAG_FIRST_PIPE_INSTANCE</c>.
        /// Otherwise a pipe of the same name that another process created first would be joined,
        /// and its owner's access list, not <see cref="BuildPipeSecurity"/>, would guard the host.
        /// </remarks>
        private NamedPipeServerStream CreatePipe(bool firstInstance) {
            return CreatePipeNative(BuildPipeSecurityDescriptor(), firstInstance);
        }

        private const uint PipeAccessDuplex = 0x3;
        private const uint FileFlagFirstPipeInstance = 0x80000;
        private const uint FileFlagOverlapped = 0x40000000;
        private const uint PipeRejectRemoteClients = 0x8;
        private const int TokenIntegrityLevelClass = 25;
        private const uint SddlRevision1 = 1;
        private const uint HighMandatoryRid = 0x3000;
        private const string MandatoryLabelPrefix = "S-1-16-";

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes {
            public int Length;
            public IntPtr SecurityDescriptor;
            public int InheritHandle;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafePipeHandle CreateNamedPipe(
            string name, uint openMode, uint pipeMode, uint maxInstances,
            uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SecurityAttributes securityAttributes);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation,
            int tokenInformationLength, out int returnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
            string stringSecurityDescriptor, uint stringSdRevision,
            out IntPtr securityDescriptor, out uint securityDescriptorSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr handle);

        private NamedPipeServerStream CreatePipeNative(byte[] securityDescriptor, bool firstInstance) {
            var descriptor = GCHandle.Alloc(securityDescriptor, GCHandleType.Pinned);
            try {
                var attributes = new SecurityAttributes {
                    Length = Marshal.SizeOf(typeof(SecurityAttributes)),
                    SecurityDescriptor = descriptor.AddrOfPinnedObject(),
                };
                var openMode = PipeAccessDuplex | FileFlagOverlapped | (firstInstance ? FileFlagFirstPipeInstance : 0);
                var handle = CreateNamedPipe(@"\\.\pipe\" + pipeName, openMode, PipeRejectRemoteClients, (uint)maxConnections, 0, 0, 0, ref attributes);
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
            }
            finally {
                descriptor.Free();
            }
        }

        internal static byte[] BuildPipeSecurityDescriptor() {
            var daclSddl = BuildPipeSecurity().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            var sddl = BuildPipeSecuritySddl(daclSddl, ReadElevatedIntegritySid());
            return ConvertSddlToBinary(sddl);
        }

        internal static string BuildPipeSecuritySddl(string daclSddl, string mandatoryIntegritySid) {
            if (string.IsNullOrEmpty(mandatoryIntegritySid))
                return daclSddl;
            return daclSddl + "S:(ML;;NWNR;;;" + mandatoryIntegritySid + ")";
        }

        internal static byte[] ConvertSddlToBinary(string sddl) {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, SddlRevision1, out var ptr, out var size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try {
                var bytes = new byte[size];
                Marshal.Copy(ptr, bytes, 0, (int)size);
                return bytes;
            }
            finally {
                LocalFree(ptr);
            }
        }

        internal static string TryParseHighIntegritySid(string sidValue) {
            if (string.IsNullOrEmpty(sidValue) || !sidValue.StartsWith(MandatoryLabelPrefix, StringComparison.Ordinal))
                return null;
            var ridText = sidValue.Substring(MandatoryLabelPrefix.Length);
            if (!uint.TryParse(ridText, NumberStyles.None, CultureInfo.InvariantCulture, out var rid) || rid < HighMandatoryRid)
                return null;
            return sidValue;
        }

        /// <remarks>
        /// Fails closed: if the current process token's mandatory integrity level cannot be read,
        /// throws instead of omitting the mandatory label SACL.
        /// </remarks>
        internal static string ReadElevatedIntegritySid() {
            using (var identity = WindowsIdentity.GetCurrent()) {
                var sid = ReadTokenIntegritySid(identity.Token);
                return TryParseHighIntegritySid(sid);
            }
        }

        private static string ReadTokenIntegritySid(IntPtr token) {
            GetTokenInformation(token, TokenIntegrityLevelClass, IntPtr.Zero, 0, out var length);
            if (length <= 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not query token integrity level buffer size.");
            var buffer = Marshal.AllocHGlobal(length);
            try {
                if (!GetTokenInformation(token, TokenIntegrityLevelClass, buffer, length, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read token integrity level.");
                var sidPtr = Marshal.ReadIntPtr(buffer);
                if (sidPtr == IntPtr.Zero)
                    throw new InvalidOperationException("Token integrity level SID pointer was null.");
                return new SecurityIdentifier(sidPtr).Value;
            }
            finally {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static PipeSecurity BuildPipeSecurity() {
            var security = new PipeSecurity();
            using (var identity = WindowsIdentity.GetCurrent()) {
                security.AddAccessRule(
                    new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
            security.AddAccessRule(
                new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                    PipeAccessRights.FullControl,
                    AccessControlType.Deny));
            return security;
        }
    }
}
