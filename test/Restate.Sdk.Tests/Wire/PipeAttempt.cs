using System.Buffers;
using System.IO.Pipelines;
using Microsoft.Extensions.Logging;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk.Tests.Wire;

/// <summary>
///     One attempt over bare pipes. A flush stays pending until the test reads the response, and a write
///     during that time throws, because <see cref="PipeWriter" /> does not allow it.
/// </summary>
internal sealed class PipeAttempt : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly CancellationTokenSource _aborted = new();
    private readonly Task _ended;
    private readonly Pipe _request = new();
    private readonly Pipe _response = new(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));

    public PipeAttempt(Func<WorkflowContext, Task<string>> body, ILoggerFactory? log = null)
    {
        var handler = new HandlerDefinition
        {
            Name = "Run",
            IsShared = false,
            Invoker = async (_, context, _, _) => await body((WorkflowContext)context)
        };
        var service = new ServiceDefinition
        {
            Name = "Scripted",
            Type = ServiceType.Workflow,
            Factory = _ => new object(),
            Handlers = [handler]
        };

        Send(new ServerJournal("") { Key = "key" }.BeginAttempt());
        _ended = Task.Run(() => new InvocationHandler(log).HandleAsync(_request.Reader, new StrictWriter(_response.Writer),
            service, handler, null!, ServiceProtocolVersion.V7, _aborted.Token));
    }

    public void Dispose()
    {
        _response.Reader.Complete();
        _request.Writer.Complete();
        _aborted.Dispose();
    }

    public void Send(byte[] frames)
    {
        _request.Writer.Write(frames);
        _ = _request.Writer.FlushAsync();
    }

    public void CloseRequest()
    {
        _request.Writer.Complete();
    }

    public void Abort()
    {
        _aborted.Cancel();
    }

    /// <summary>Breaks both directions, as a lost connection does.</summary>
    public async Task LoseConnectionAsync()
    {
        await _response.Reader.CompleteAsync();
        await _request.Writer.CompleteAsync(new IOException("The connection was lost."));
        await _ended.WaitAsync(Timeout);
    }

    /// <summary>Everything the attempt still writes, up to its end.</summary>
    public async Task<List<Frame>> ReadToEndAsync()
    {
        using var body = new MemoryStream();
        await _response.Reader.CopyToAsync(body).WaitAsync(Timeout);
        await _ended.WaitAsync(Timeout);
        return Frame.ParseAll(body.ToArray());
    }

    /// <summary>Reads the frames that arrive, up to and including one of the given type.</summary>
    public async Task UntilAsync(MessageType type)
    {
        while (true)
        {
            var read = await _response.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            var frames = Frame.ParseAll(read.Buffer.ToArray());
            _response.Reader.AdvanceTo(read.Buffer.End);
            if (frames.Exists(frame => frame.Type == type))
                return;
            Assert.False(read.IsCompleted, $"The attempt ended before it wrote {type}.");
        }
    }

    /// <summary>Whether something was flushed that the test has not read.</summary>
    public bool HasUnread()
    {
        if (!_response.Reader.TryRead(out var read))
            return false;
        _response.Reader.AdvanceTo(read.Buffer.Start);
        return !read.Buffer.IsEmpty;
    }

    private sealed class StrictWriter(PipeWriter inner) : PipeWriter
    {
        private volatile Task _flush = Task.CompletedTask;

        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            ThrowIfFlushing();
            return inner.GetMemory(sizeHint);
        }

        public override Span<byte> GetSpan(int sizeHint = 0)
        {
            ThrowIfFlushing();
            return inner.GetSpan(sizeHint);
        }

        public override void Advance(int bytes)
        {
            ThrowIfFlushing();
            inner.Advance(bytes);
        }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            var flush = inner.FlushAsync(cancellationToken).AsTask();
            _flush = flush;
            return new ValueTask<FlushResult>(flush);
        }

        public override void CancelPendingFlush()
        {
            inner.CancelPendingFlush();
        }

        public override void Complete(Exception? exception = null)
        {
            inner.Complete(exception);
        }

        private void ThrowIfFlushing()
        {
            if (!_flush.IsCompleted)
                throw new InvalidOperationException("The pipe was written to while its flush was pending.");
        }
    }
}
