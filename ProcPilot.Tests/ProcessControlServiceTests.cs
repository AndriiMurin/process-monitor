using System.ComponentModel;
using System.Diagnostics;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure.Services;

namespace ProcPilot.Tests;

public class ProcessControlServiceTests
{
    private static Process StartControlledTestProcess()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 30\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start controlled test process.");
    }

    [Fact]
    public void TerminateProcess_KillsControlledTestProcess()
    {
        using var testProcess = StartControlledTestProcess();
        try
        {
            var service = new ProcessControlService();
            var result = service.TerminateProcess(testProcess.Id, "powershell");

            Assert.True(result.IsSuccess);
            Assert.Equal(ProcessTerminationStatus.Success, result.Status);
            Assert.True(testProcess.WaitForExit(3000));
        }
        finally
        {
            if (!testProcess.HasExited)
            {
                testProcess.Kill();
            }
        }
    }

    [Fact]
    public void TerminateProcess_ReturnsNotFound_WhenExpectedNameDoesNotMatch()
    {
        using var testProcess = StartControlledTestProcess();
        try
        {
            var service = new ProcessControlService();
            var result = service.TerminateProcess(testProcess.Id, "definitely_wrong_name");

            Assert.False(result.IsSuccess);
            Assert.Equal(ProcessTerminationStatus.NotFound, result.Status);
            Assert.False(testProcess.HasExited);
        }
        finally
        {
            if (!testProcess.HasExited)
            {
                testProcess.Kill();
            }
        }
    }

    [Fact]
    public void TerminateProcess_KillsControlledTestProcess_WhenExpectedStartTimeMatches()
    {
        using var testProcess = StartControlledTestProcess();
        try
        {
            var service = new ProcessControlService();
            var startTimeUtc = testProcess.StartTime.ToUniversalTime();
            var result = service.TerminateProcess(testProcess.Id, "powershell", startTimeUtc);

            Assert.True(result.IsSuccess);
            Assert.Equal(ProcessTerminationStatus.Success, result.Status);
            Assert.True(testProcess.WaitForExit(3000));
        }
        finally
        {
            if (!testProcess.HasExited)
            {
                testProcess.Kill();
            }
        }
    }

    [Fact]
    public void TerminateProcess_ReturnsNotFound_WhenExpectedStartTimeDoesNotMatch()
    {
        using var testProcess = StartControlledTestProcess();
        try
        {
            var service = new ProcessControlService();
            var wrongStartTime = testProcess.StartTime.ToUniversalTime().AddMinutes(-5);
            var result = service.TerminateProcess(testProcess.Id, "powershell", wrongStartTime);

            Assert.False(result.IsSuccess);
            Assert.Equal(ProcessTerminationStatus.NotFound, result.Status);
            Assert.False(testProcess.HasExited);
        }
        finally
        {
            if (!testProcess.HasExited)
            {
                testProcess.Kill();
            }
        }
    }

    [Fact]
    public void TerminateProcess_ReturnsNotFound_ForExitedOrMissingProcess()
    {
        using var testProcess = StartControlledTestProcess();
        var pid = testProcess.Id;
        testProcess.Kill();
        testProcess.WaitForExit(3000);

        var service = new ProcessControlService();
        var result = service.TerminateProcess(pid);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProcessTerminationStatus.NotFound, result.Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void TerminateProcess_ProtectsCriticalSystemPids(int criticalPid)
    {
        var service = new ProcessControlService();
        var result = service.TerminateProcess(criticalPid);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProcessTerminationStatus.ProtectedSystemProcess, result.Status);
    }

    [Fact]
    public void TerminateProcess_ProtectsCurrentProcess()
    {
        var service = new ProcessControlService();
        var result = service.TerminateProcess(Environment.ProcessId);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProcessTerminationStatus.ProtectedSystemProcess, result.Status);
    }

    [Theory]
    [InlineData("csrss")]
    [InlineData("csrss.exe")]
    [InlineData("LSASS.EXE")]
    [InlineData("svchost")]
    public void IsProtectedProcessName_DetectsCriticalProcesses(string processName)
    {
        Assert.True(ProcessControlService.IsProtectedProcessName(processName));
    }

    [Fact]
    public void TerminateProcess_ReturnsAccessDenied_WhenKillThrowsWin32AccessDenied()
    {
        var target = new FakeProcessTarget("app") { OnKill = () => throw new Win32Exception(5, "Access is denied") };
        var service = new ProcessControlService(_ => target);

        var result = service.TerminateProcess(5000, "app");

        Assert.False(result.IsSuccess);
        Assert.Equal(ProcessTerminationStatus.AccessDenied, result.Status);
        Assert.True(target.Disposed);
    }

    [Fact]
    public void TerminateProcess_ReturnsAccessDenied_WhenUnauthorizedAccessIsThrown()
    {
        var target = new FakeProcessTarget("app") { OnKill = () => throw new UnauthorizedAccessException("Denied") };
        var service = new ProcessControlService(_ => target);

        var result = service.TerminateProcess(5001, "app");

        Assert.False(result.IsSuccess);
        Assert.Equal(ProcessTerminationStatus.AccessDenied, result.Status);
    }

    [Fact]
    public void TerminateProcess_ReturnsAlreadyExited_WhenHasExitedIsTrue()
    {
        var target = new FakeProcessTarget("app") { HasExitedOverride = true };
        var service = new ProcessControlService(_ => target);

        var result = service.TerminateProcess(5002, "app");

        Assert.False(result.IsSuccess);
        Assert.Equal(ProcessTerminationStatus.AlreadyExited, result.Status);
        Assert.False(target.Killed);
    }

    [Fact]
    public void TerminateProcess_ReturnsAlreadyExited_WhenKillThrowsInvalidOperationException()
    {
        var target = new FakeProcessTarget("app") { OnKill = () => throw new InvalidOperationException("Exited") };
        var service = new ProcessControlService(_ => target);

        var result = service.TerminateProcess(5003, "app");

        Assert.False(result.IsSuccess);
        Assert.Equal(ProcessTerminationStatus.AlreadyExited, result.Status);
    }

    [Fact]
    public void TerminateProcess_ReturnsFailed_WhenUnexpectedWin32OrNotSupportedOccurs()
    {
        var win32Service = new ProcessControlService(_ =>
            new FakeProcessTarget("app") { OnKill = () => throw new Win32Exception(1, "Incorrect function") });
        var notSupportedService = new ProcessControlService(_ =>
            new FakeProcessTarget("app") { OnKill = () => throw new NotSupportedException("Not supported") });

        Assert.Equal(ProcessTerminationStatus.Failed, win32Service.TerminateProcess(5004).Status);
        Assert.Equal(ProcessTerminationStatus.Failed, notSupportedService.TerminateProcess(5005).Status);
    }

    [Fact]
    public void TerminateProcess_ProtectsSystemProcessName_EvenIfHasExitedWouldDenyAccess()
    {
        var target = new FakeProcessTarget("csrss")
        {
            HasExitedGetter = () => throw new Win32Exception(5, "Access is denied")
        };
        var service = new ProcessControlService(_ => target);

        var result = service.TerminateProcess(5006);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProcessTerminationStatus.ProtectedSystemProcess, result.Status);
        Assert.False(target.Killed);
    }

    [Theory]
    [InlineData("csrss.exe")]
    [InlineData("svchost")]
    [InlineData("LSASS")]
    public void TerminateProcess_RejectsProtectedExpectedNameBeforeLookup(string protectedName)
    {
        var lookupCalled = false;
        var service = new ProcessControlService(_ =>
        {
            lookupCalled = true;
            return new FakeProcessTarget("other");
        });

        var result = service.TerminateProcess(5007, protectedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProcessTerminationStatus.ProtectedSystemProcess, result.Status);
        Assert.False(lookupCalled);
    }

    private sealed class FakeProcessTarget(string processName) : ProcessControlService.IProcessTarget
    {
        public string ProcessName { get; } = processName;
        public bool HasExitedOverride { get; set; }
        public Func<bool>? HasExitedGetter { get; set; }
        public bool HasExited => HasExitedGetter?.Invoke() ?? HasExitedOverride;
        public DateTime StartTime { get; set; } = new(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        public Action? OnKill { get; set; }
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }

        public void Kill()
        {
            OnKill?.Invoke();
            Killed = true;
        }

        public void Dispose() => Disposed = true;
    }
}
