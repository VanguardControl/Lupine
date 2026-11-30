using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared.Console;
using Robust.Shared.Maths;
using Robust.Shared.Player;
using Robust.Shared.Toolshed;
using Robust.Shared.Toolshed.Errors;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Shared.Toolshed;

/// <summary>
/// Lupine: a player's cached invocation context never runs as the server console, and the shared console context
/// writes to the shell that called it.
/// </summary>
[TestFixture]
internal sealed class ToolshedSessionTest : RobustIntegrationTest
{
    /// <summary>
    /// A player who ran a command, left and came back must be checked as themselves before they are in game.
    /// Before the fix, the cached context had no session until InGame and passed every check as the console.
    /// </summary>
    [Test]
    public async Task ReconnectedPlayerIsNotConsole()
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();

        var toolshed = server.ResolveDependency<ToolshedManager>();
        var conHost = server.ResolveDependency<IConsoleHost>();
        toolshed.ActivePermissionController = new ConsoleOnly();

        var first = await server.AddDummySession("toolshed_reconnect");
        await server.WaitAssertion(() =>
        {
            server.PlayerMan.JoinGame(first);
            var shell = new ConsoleShell(conHost, first, false);
            Assert.That(toolshed.InvokeCommand(shell, "testint", null, out _, out _), Is.False);
        });

        await server.RemoveDummySession(first);
        var second = await server.AddDummySession("toolshed_reconnect");
        Assert.That(second.UserId, Is.EqualTo(first.UserId));
        Assert.That(second.Status, Is.EqualTo(Robust.Shared.Enums.SessionStatus.Connected));

        await server.WaitAssertion(() =>
        {
            var shell = new ConsoleShell(conHost, second, false);
            Assert.That(toolshed.InvokeCommand(shell, "testint", null, out var result, out var ctx), Is.False);
            Assert.That(result, Is.Null);
            Assert.That(ctx.Session, Is.SameAs(second));

            var completions = toolshed.GetCompletions(shell, "testint ");
            Assert.That(completions?.Hint, Does.StartWith("Insufficient permissions"));
        });
    }

    /// <summary>
    /// The host and every sudo caller share one console context. Its output must reach whoever is calling, not
    /// whichever shell created it.
    /// </summary>
    [Test]
    public async Task ConsoleContextWritesToCallingShell()
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();

        var toolshed = server.ResolveDependency<ToolshedManager>();
        var conHost = server.ResolveDependency<IConsoleHost>();
        var first = new RecordingShell(conHost);
        var second = new RecordingShell(conHost);

        await server.WaitAssertion(() =>
        {
            Assert.That(toolshed.InvokeCommand(first, "testwriteline", null, out _, out _));
            Assert.That(toolshed.InvokeCommand(second, "testwriteline", null, out _, out _));
        });

        Assert.That(first.Lines, Is.EqualTo(new[] { "ping" }));
        Assert.That(second.Lines, Is.EqualTo(new[] { "ping" }));
    }

    /// <summary>Allows the console (no session) and denies every player, like content does for a non-admin.</summary>
    private sealed class ConsoleOnly : IPermissionController
    {
        public bool CheckInvokable(CommandSpec command, ICommonSession? user, out IConError? error)
        {
            error = user == null ? null : new PlayerDeniedError();
            return user == null;
        }
    }

    private sealed record PlayerDeniedError : IConError
    {
        public FormattedMessage DescribeInner() => FormattedMessage.FromUnformatted("Denied.");
        public string? Expression { get; set; }
        public Vector2i? IssueSpan { get; set; }
        public StackTrace? Trace { get; set; }
    }

    /// <summary>A console-side shell (no player) that keeps what is written to it.</summary>
    private sealed class RecordingShell(IConsoleHost host) : IConsoleShell
    {
        public readonly List<string> Lines = new();

        public IConsoleHost ConsoleHost => host;
        public bool IsLocal => true;
        public bool IsServer => true;
        public ICommonSession? Player => null;

        public void ExecuteCommand(string command) { }
        public void RemoteExecuteCommand(string command) { }
        public void WriteLine(string text) => Lines.Add(text);
        public void WriteLine(FormattedMessage message) => Lines.Add(message.ToString());
        public void WriteError(string text) => Lines.Add(text);
        public void Clear() { }
    }
}

[ToolshedCommand]
internal sealed class TestWriteLineCommand : ToolshedCommand
{
    [CommandImplementation] public void Impl(IInvocationContext ctx) => ctx.WriteLine("ping");
}
