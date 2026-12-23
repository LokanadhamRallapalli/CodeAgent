using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace UseCaseAgent;

public enum Decision { Reject, Approve, ApproveAll }

/// <summary>How the agent talks to whoever hosts it (the VS Code extension, or a test).</summary>
public interface IHost
{
    void Send(JsonObject message);
    Task<Decision> AskAsync(JsonObject request, CancellationToken ct);
}

/// <summary>One JSON object per line over stdin/stdout.</summary>
public sealed class StdioHost : IHost
{
    private readonly StreamWriter _out =
        new(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Decision>> _pending = new();
    private int _nextId;

    public void Send(JsonObject message)
    {
        lock (_out) _out.WriteLine(message.ToJsonString());
    }

    public async Task<Decision> AskAsync(JsonObject request, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId).ToString();
        var tcs = new TaskCompletionSource<Decision>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        request["type"] = "approval";
        request["id"] = id;
        Send(request);
        try { return await tcs.Task.WaitAsync(ct); }
        finally { _pending.TryRemove(id, out _); }
    }

    public void Resolve(string id, string? decision)
    {
        if (_pending.TryGetValue(id, out var tcs))
            tcs.TrySetResult(decision switch
            {
                "approve" => Decision.Approve,
                "approveAll" => Decision.ApproveAll,
                _ => Decision.Reject, // anything unexpected is a no
            });
    }
}
