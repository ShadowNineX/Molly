using System.Diagnostics;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class SteamLobbyLifetimeTests
{
    [Theory]
    [InlineData("molly-drg://lobby/", true)]
    [InlineData("MOLLY-DRG://LOBBY/", true)]
    [InlineData("molly-drg://lobby/?game=42", false)]
    [InlineData("molly-drg://lobby/#fragment", false)]
    [InlineData("molly-drg://user@lobby/", false)]
    [InlineData("molly-drg://lobby/other", false)]
    [InlineData("molly-drg://lobby.example/", false)]
    [InlineData("https://lobby/", false)]
    [InlineData(null, false)]
    public void OnlyTheFixedLocalLinkIsAccepted(string? uri, bool accepted) =>
        Assert.Equal(accepted, SteamModListReporter.IsLobbyActivation(uri));

    [Theory]
    [InlineData(null)]
    [InlineData("--molly-steam-lobby")]
    [InlineData("molly-drg://lobby/?game=42")]
    public async Task OrdinaryLaunchAndInvalidActivationsDoNotOpenProfiles(string? activation)
    {
        await SteamModListReporter.RunForActivationAsync(activation, "\0", TestContext.Current.CancellationToken);
    }

    [Fact]
    public void RepeatedActivationsCannotStartASecondReporterForTheSameGame()
    {
        if (!OperatingSystem.IsWindows()) return;
        using (var first = SteamModListReporter.TryClaimSession(Environment.ProcessId))
        {
            Assert.NotNull(first);
            using var duplicate = SteamModListReporter.TryClaimSession(Environment.ProcessId);
            Assert.Null(duplicate);
        }

        using var next = SteamModListReporter.TryClaimSession(Environment.ProcessId);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task GameExitCancelsReportingAndRunsCleanupWithoutTheUi()
    {
        if (!OperatingSystem.IsWindows()) return;
        var token = TestContext.Current.CancellationToken;
        // A controlled stand-in for the game. Closing the pipe lets sort exit normally.
        using var game = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sort.exe"))
        {
            InheritedHandles = [],
            RedirectStandardInput = true,
            CreateNoWindow = true,
            KillOnParentExit = true
        })!;
        using var input = game.StandardInput;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool disposed = false;
        var session = SteamModListReporter.RunUntilExitAsync(game, async stop =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, stop); }
            finally { disposed = true; }
        }, token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.False(session.IsCompleted);
        input.Close();
        await session.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(game.HasExited);
        Assert.True(disposed);
        await SteamModListReporter.RunUntilExitAsync(game, _ => throw new InvalidOperationException("Exited game restarted reporting."), token);
    }

    [Fact]
    public async Task EarlyReportingExitDoesNotWaitForOrStopTheGame()
    {
        var token = TestContext.Current.CancellationToken;
        using var game = Process.GetCurrentProcess();
        await SteamModListReporter.RunUntilExitAsync(game, _ => Task.CompletedTask, token)
            .WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.False(game.HasExited);
    }

    [Fact]
    public async Task CancellationBoundsAStuckReporterWithoutTerminatingTheGame()
    {
        var token = TestContext.Current.CancellationToken;
        using var game = Process.GetCurrentProcess();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var session = SteamModListReporter.RunUntilExitAsync(game, _ =>
            {
                started.SetResult();
                return blocked.Task;
            }, stop.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await stop.CancelAsync();
            await session.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.False(game.HasExited);
        }
        finally { blocked.TrySetResult(); }
    }
}
