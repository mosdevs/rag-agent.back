using System.Diagnostics;
using System.Text.Json;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Infrastructure.Rag;
using Microsoft.Extensions.Options;
using Xunit;

namespace CRA.ChatService.Tests.Contracts;

[Collection(PythonProcessEnvironmentCollection.Name)]
public sealed class PythonRagClientTests
{
    [Fact]
    public async Task Frozen_library_bridge_returns_Persian_answer_and_restores_clarification_in_a_fresh_process()
    {
        var root = SourceRoot();
        using var limiter = new PythonRagProcessLimiter();
        var options = Options.Create(new PythonRagOptions
        {
            PythonExecutable = PythonTestRuntime.Executable,
            RagRoot = Path.Combine(root, "CRA.RagService", "Bridge", "tests", "fixtures", "rag"),
            BridgePath = Path.Combine(root, "CRA.RagService", "Bridge", "rag_bridge.py")
        });
        var client = new PythonRagClient(options, limiter);
        Assert.True(await client.CheckAsync(CancellationToken.None).ConfigureAwait(true));
        Assert.Equal("پاسخ: سلام", string.Concat(await CollectAsync(client, Request("سلام")).ConfigureAwait(true)));
        Assert.Null(client.CompletionPending);
        Assert.Equal("کدام موضوع؟", string.Concat(await CollectAsync(client, Request("clarify")).ConfigureAwait(true)));
        var pending = Assert.IsType<RagPending>(client.CompletionPending);
        Assert.Equal("clarify", pending.UserQuery);
        Assert.Empty(pending.ClarificationHistory);
        var restarted = new PythonRagClient(options, limiter);
        Assert.Equal("پاسخ: شبکه", string.Concat(await CollectAsync(restarted, Request("شبکه") with { Pending = pending }).ConfigureAwait(true)));
        Assert.Null(restarted.CompletionPending);
        Assert.Equal("اول | دوم", string.Concat(await CollectAsync(restarted, Request("history") with
        {
            Messages = [new RagMessage("user", "اول"), new RagMessage("assistant", "دوم")]
        }).ConfigureAwait(true)));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("malformed")]
    [InlineData("invalid-utf8")]
    [InlineData("oversize-line")]
    [InlineData("oversize-answer")]
    [InlineData("error")]
    [InlineData("exit")]
    [InlineData("after-done")]
    [InlineData("incomplete-line")]
    [InlineData("invalid-pending")]
    [InlineData("mismatched-pending")]
    public async Task Invalid_process_output_never_completes_or_saves_pending_state(string scenario)
    {
        using var fixture = new ScriptFixture("""
            import json, sys
            request = json.load(sys.stdin)
            scenario = request['question']
            if scenario == 'truncated':
                print(json.dumps({'token':'partial'}))
            elif scenario == 'malformed':
                print('{broken')
            elif scenario == 'invalid-utf8':
                sys.stdout.buffer.write(b'\xff\n')
            elif scenario == 'oversize-line':
                print('x'*16385)
            elif scenario == 'oversize-answer':
                for index in range(9): print(json.dumps({'token':'x'*4000}))
            elif scenario == 'error':
                print(json.dumps({'error':'PRIVATE PROVIDER TEXT'}))
            elif scenario == 'after-done':
                print(json.dumps({'token':'answer'}))
                print(json.dumps({'done':True,'pending':None}))
                print(json.dumps({'token':'extra'}))
            elif scenario == 'incomplete-line':
                sys.stdout.write(json.dumps({'token':'answer'}))
            elif scenario == 'invalid-pending':
                print(json.dumps({'token':'answer'}))
                print(json.dumps({'done':True,'pending':{'userQuery':'q'}}))
            elif scenario == 'mismatched-pending':
                print(json.dumps({'token':'answer'}))
                print(json.dumps({'done':True,'pending':{'userQuery':'q','clarificationHistory':[],'clarificationQuestion':'other'}}))
            else:
                print(json.dumps({'token':'answer'}))
                print(json.dumps({'done':True,'pending':None}))
                sys.exit(1)
            """);
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(fixture.Client, Request(scenario))).ConfigureAwait(true);
        Assert.DoesNotContain("PRIVATE", exception.Message, StringComparison.Ordinal);
        Assert.Null(fixture.Client.CompletionPending);
    }

    [Fact]
    public async Task Requests_are_written_as_JSON_stdin_and_service_environment_is_not_inherited()
    {
        using var environment = new EnvironmentScope(new Dictionary<string, string>
        {
            ["Auth__Jwt__PrivateKeyPem"] = "test-auth-secret",
            ["ConnectionStrings__ChatDatabase"] = "test-database-secret",
            ["File__Rag__ServiceToken"] = "test-file-secret",
            ["RabbitMq__Password"] = "test-broker-secret",
            ["PYTHONPATH"] = Path.GetTempPath()
        });
        using var fixture = new ScriptFixture("""
            import json, os, sys
            request = json.load(sys.stdin)
            assert set(request) == {'question','messages','pending'}
            assert request['messages'] == [{'role':'user','content':'previous'}]
            assert not any(name.startswith(('Auth__','ConnectionStrings__','File__','RabbitMq__')) for name in os.environ)
            assert 'HOME' not in os.environ and 'PYTHONPATH' not in os.environ
            print(json.dumps({'token':request['question']},ensure_ascii=False))
            print(json.dumps({'done':True,'pending':None}))
            """);
        var question = "سلام \" \n $(false); `echo private`";
        Assert.Equal(question, string.Concat(await CollectAsync(fixture.Client, Request(question) with
        {
            Messages = [new RagMessage("user", "previous")]
        }).ConfigureAwait(true)));
    }

    [Fact]
    public async Task Python_process_preserves_Windows_runtime_and_temporary_directory_environment()
    {
        var windowsRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? Path.GetTempPath();
        var expected = new Dictionary<string, string>
        {
            ["SystemRoot"] = windowsRoot,
            ["WINDIR"] = windowsRoot,
            ["TEMP"] = Path.GetTempPath(),
            ["TMP"] = Path.GetTempPath()
        };
        using var environment = new EnvironmentScope(expected);
        using var fixture = new ScriptFixture("""
            import json, os, sys, tempfile
            json.load(sys.stdin)
            with tempfile.TemporaryFile() as temporary:
                temporary.write(b'working')
            values = {name: os.environ.get(name) for name in ('SystemRoot','WINDIR','TEMP','TMP')}
            print(json.dumps({'token':json.dumps(values)}))
            print(json.dumps({'done':True,'pending':None}))
            """);
        var output = string.Concat(await CollectAsync(fixture.Client, Request()).ConfigureAwait(true));
        var actual = JsonSerializer.Deserialize<Dictionary<string, string>>(output);
        Assert.NotNull(actual);
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (name, value) in expected) Assert.Equal(value, actual[name]);
    }

    [Fact]
    public async Task Cancellation_kills_process_and_releases_the_process_slot()
    {
        using var fixture = new ScriptFixture("""
            import json, os, sys, time
            request = json.load(sys.stdin)
            print(json.dumps({'token':str(os.getpid())}),flush=True)
            time.sleep(120)
            """);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stream = fixture.Client.StreamAsync(Request(), cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        await using var streamLifetime = stream.ConfigureAwait(true);
        Assert.True(await stream.MoveNextAsync().ConfigureAwait(true));
        var processId = int.Parse(stream.Current, System.Globalization.CultureInfo.InvariantCulture);
        var next = stream.MoveNextAsync().AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next).ConfigureAwait(true);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(processId));
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CollectAsync(fixture.Client, Request(), preCancelled.Token)).ConfigureAwait(true);
    }

    [Theory]
    [InlineData("attachment")]
    [InlineData("question")]
    [InlineData("history")]
    [InlineData("role")]
    [InlineData("pending")]
    public async Task Unsupported_scope_or_request_bounds_prevent_starting_the_process(string scenario)
    {
        using var limiter = new PythonRagProcessLimiter();
        var client = new PythonRagClient(Options.Create(new PythonRagOptions { BridgePath = "/does/not/exist" }), limiter);
        var request = scenario switch
        {
            "attachment" => Request() with { AttachedFileIds = [Guid.NewGuid()] },
            "question" => Request(new string('x', 4001)),
            "history" => Request() with { Messages = Enumerable.Repeat(new RagMessage("user", "x"), 21).ToArray() },
            "role" => Request() with { Messages = [new RagMessage("system", "x")] },
            _ => Request() with { Pending = new RagPending("q", [], new string('x', 4001)) }
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(client, request)).ConfigureAwait(true);
    }

    [Fact]
    public async Task Readiness_returns_false_for_missing_runtime_and_failed_process_check()
    {
        using var limiter = new PythonRagProcessLimiter();
        var missing = new PythonRagClient(Options.Create(new PythonRagOptions { BridgePath = "/does/not/exist" }), limiter);
        Assert.False(await missing.CheckAsync(CancellationToken.None).ConfigureAwait(true));
        using var failed = new ScriptFixture("print('{\"error\":\"RAG_UNAVAILABLE\"}')\nraise SystemExit(1)");
        Assert.False(await failed.Client.CheckAsync(CancellationToken.None).ConfigureAwait(true));
    }

    [Theory]
    [InlineData("print('{broken')")]
    [InlineData("import sys; sys.stdout.write('{')")]
    [InlineData("import sys; sys.stdout.buffer.write(b'\\xff\\n')")]
    [InlineData("print('x'*16385)")]
    public async Task Readiness_returns_false_for_malformed_process_output(string script)
    {
        using var fixture = new ScriptFixture(script);
        Assert.False(await fixture.Client.CheckAsync(CancellationToken.None).ConfigureAwait(true));
    }

    [Fact]
    public async Task Readiness_remains_healthy_when_generation_capacity_is_occupied()
    {
        using var fixture = new ScriptFixture("""
            import json, sys, time
            if '--check' in sys.argv:
                print(json.dumps({'ready':True}))
                sys.exit(0)
            json.load(sys.stdin)
            print(json.dumps({'token':'started'}),flush=True)
            time.sleep(120)
            """);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = fixture.Client.StreamAsync(Request(), cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        await using var firstLifetime = first.ConfigureAwait(true);
        var second = fixture.Client.StreamAsync(Request(), cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        await using var secondLifetime = second.ConfigureAwait(true);
        Assert.True(await first.MoveNextAsync().ConfigureAwait(true));
        Assert.True(await second.MoveNextAsync().ConfigureAwait(true));
        Assert.True(await fixture.Client.CheckAsync(cancellation.Token).ConfigureAwait(true));
    }

    [Theory]
    [InlineData("absolute", true)]
    [InlineData("relative-executable", false)]
    [InlineData("relative-root", false)]
    [InlineData("relative-bridge", false)]
    public void Python_configuration_requires_absolute_paths(string scenario, bool expected) =>
        Assert.Equal(expected, PythonRagOptions.IsValid(new PythonRagOptions
        {
            PythonExecutable = scenario == "relative-executable" ? "python3" : Path.Combine(Path.GetTempPath(), "python"),
            RagRoot = scenario == "relative-root" ? "../rag" : Path.GetTempPath(),
            BridgePath = scenario == "relative-bridge" ? "bridge.py" : Path.Combine(Path.GetTempPath(), "bridge.py")
        }));

    private static RagRequest Request(string question = "question") => new(Guid.NewGuid(), Guid.NewGuid(), question, []);

    private static async Task<IReadOnlyList<string>> CollectAsync(IRagClient client, RagRequest request, CancellationToken cancellationToken = default)
    {
        var tokens = new List<string>();
        await foreach (var token in client.StreamAsync(request, cancellationToken).ConfigureAwait(true)) tokens.Add(token);
        return tokens;
    }

    private static string SourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CRA.RagChatbot.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Cannot locate backend source root.");
    }

    private sealed class ScriptFixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "cra-rag-process-" + Guid.NewGuid().ToString("N"));
        private readonly PythonRagProcessLimiter limiter = new();
        public PythonRagClient Client { get; }

        public ScriptFixture(string script)
        {
            Directory.CreateDirectory(directory);
            var bridge = Path.Combine(directory, "bridge.py");
            File.WriteAllText(bridge, script);
            Client = new PythonRagClient(Options.Create(new PythonRagOptions
            {
                PythonExecutable = PythonTestRuntime.Executable,
                RagRoot = directory,
                BridgePath = bridge
            }), limiter);
        }

        public void Dispose()
        {
            limiter.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class EnvironmentScope : IDisposable
    {
        private readonly Dictionary<string, string?> original;

        public EnvironmentScope(IReadOnlyDictionary<string, string> values)
        {
            original = values.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
            foreach (var (name, value) in values) Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose()
        {
            foreach (var (name, value) in original) Environment.SetEnvironmentVariable(name, value);
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PythonProcessEnvironmentCollection
{
    public const string Name = "Python process environment";
}
