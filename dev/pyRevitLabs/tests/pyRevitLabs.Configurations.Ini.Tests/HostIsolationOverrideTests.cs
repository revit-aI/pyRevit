using System;
using System.IO;
using pyRevitLabs.Common;

namespace pyRevitLabs.Configurations.Ini.Tests;

[CollectionDefinition("EnvOverride", DisableParallelization = true)]
public sealed class EnvOverrideCollection { }

[Collection("EnvOverride")]
public class HostIsolationOverrideTests : IDisposable
{
    private readonly string _root;
    private readonly string? _prevPathEnv;
    private readonly string? _prevProgramDataEnv;
    private readonly string? _prevAgentEnv;
    private readonly string? _prevScopeEnv;
    private readonly string? _prevIgnoreEnv;

    public HostIsolationOverrideTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"hostiso_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _prevPathEnv = Environment.GetEnvironmentVariable(PyRevitLabsConsts.PyRevitPathOverrideEnvVar);
        _prevProgramDataEnv = Environment.GetEnvironmentVariable(PyRevitLabsConsts.PyRevitProgramDataPathOverrideEnvVar);
        _prevAgentEnv = Environment.GetEnvironmentVariable(PyRevitLabsConsts.PyRevitAgentDirOverrideEnvVar);
        _prevScopeEnv = Environment.GetEnvironmentVariable(PyRevitInstallScope.ConfigScopeEnvVar);
        _prevIgnoreEnv = Environment.GetEnvironmentVariable(PyRevitLabsConsts.PyRevitIgnoreLocalConfigEnvVar);
    }

    public void Dispose()
    {
        PyRevitLabsConsts.PyRevitPathOverride = null;
        PyRevitLabsConsts.PyRevitProgramDataPathOverride = null;
        PyRevitLabsConsts.AgentPathOverride = null;
        PyRevitInstallScope.ConfigScopeOverride = null;
        PyRevitInstallScope.IgnoreLocalConfigOverride = null;
        PyRevitInstallScope.SetRuntimeInstallRoot(null);
        Environment.SetEnvironmentVariable(PyRevitLabsConsts.PyRevitPathOverrideEnvVar, _prevPathEnv);
        Environment.SetEnvironmentVariable(PyRevitLabsConsts.PyRevitProgramDataPathOverrideEnvVar, _prevProgramDataEnv);
        Environment.SetEnvironmentVariable(PyRevitLabsConsts.PyRevitAgentDirOverrideEnvVar, _prevAgentEnv);
        Environment.SetEnvironmentVariable(PyRevitInstallScope.ConfigScopeEnvVar, _prevScopeEnv);
        Environment.SetEnvironmentVariable(PyRevitLabsConsts.PyRevitIgnoreLocalConfigEnvVar, _prevIgnoreEnv);
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void InProcessPathOverrides_WinOverEnvironmentWithoutMutatingEnv()
    {
        var envUser = Path.Combine(_root, "env-user");
        var envMachine = Path.Combine(_root, "env-machine");
        var envAgent = Path.Combine(_root, "env-agent");
        var isoUser = Path.Combine(_root, "iso-user");
        var isoMachine = Path.Combine(_root, "iso-machine");
        var isoAgent = Path.Combine(_root, "iso-agent");

        Environment.SetEnvironmentVariable(PyRevitLabsConsts.PyRevitPathOverrideEnvVar, envUser);
        Environment.SetEnvironmentVariable(PyRevitLabsConsts.PyRevitProgramDataPathOverrideEnvVar, envMachine);
        Environment.SetEnvironmentVariable(PyRevitLabsConsts.PyRevitAgentDirOverrideEnvVar, envAgent);

        PyRevitLabsConsts.PyRevitPathOverride = isoUser;
        PyRevitLabsConsts.PyRevitProgramDataPathOverride = isoMachine;
        PyRevitLabsConsts.AgentPathOverride = isoAgent;

        Assert.Equal(isoUser, PyRevitLabsConsts.PyRevitPath);
        Assert.Equal(isoMachine, PyRevitLabsConsts.PyRevitProgramDataPath);
        Assert.Equal(isoAgent, PyRevitLabsConsts.AgentPath);
        Assert.Equal(envUser, Environment.GetEnvironmentVariable(PyRevitLabsConsts.PyRevitPathOverrideEnvVar));
    }

    [Fact]
    public void InProcessScopeAndLocalConfigOverrides_WinOverEnvironment()
    {
        var cloneDir = Path.Combine(_root, "clone");
        Directory.CreateDirectory(cloneDir);
        File.WriteAllText(Path.Combine(cloneDir, "pyRevitfile"), "");
        File.WriteAllText(Path.Combine(cloneDir, PyRevitLabsConsts.DefaultConfigsFileName), "[core]\n");

        Environment.SetEnvironmentVariable(PyRevitInstallScope.ConfigScopeEnvVar, PyRevitInstallScope.ConfigScopeAllUsers);
        Environment.SetEnvironmentVariable(PyRevitLabsConsts.PyRevitIgnoreLocalConfigEnvVar, null);

        PyRevitInstallScope.SetRuntimeInstallRoot(cloneDir);
        PyRevitInstallScope.ConfigScopeOverride = PyRevitInstallScope.ConfigScopePerUser;
        PyRevitInstallScope.IgnoreLocalConfigOverride = true;

        Assert.False(PyRevitInstallScope.IsAllUsersInstall());
        Assert.Null(PyRevitInstallScope.GetLocalConfigFilePath());
    }
}
