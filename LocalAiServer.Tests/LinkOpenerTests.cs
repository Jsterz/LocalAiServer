using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Regression tests for
/// <see cref="LinkOpener.DownloadAsync(string, HttpClient, string, long, CancellationToken)"/>:
/// chat-link downloads must enforce a byte cap (declared or actual), clean up only the
/// partial file they created on any failure, never overwrite an existing file, and keep
/// numeric-suffix naming. No test touches the network: requests run through a fake handler.
/// </summary>
public sealed class LinkOpenerTests
{
    private const string Url = "https://example.test/report.pdf";

    // ---------------------------------------------------------------------
    // Size limit
    // ---------------------------------------------------------------------

    [Fact]
    public async Task DeclaredContentLengthAboveLimit_IsRejectedBeforeCreatingFile()
    {
        using var dir = new TestDirectory();
        var streamCreated = false;
        using var client = new HttpClient(new FakeHandler(_ => Respond(
            new FakeContent(21, declaredLength: 21, () =>
            {
                streamCreated = true;
                return new MemoryStream(new byte[21]);
            }))));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => LinkOpener.DownloadAsync(Url, client, dir.Path, 20, CancellationToken.None));

        Assert.Equal("The file is too large to download.", exception.Message);
        Assert.False(streamCreated);
        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
    }

    [Fact]
    public async Task UnknownLengthAboveLimit_IsRejectedAndPartialFileRemoved()
    {
        using var dir = new TestDirectory();
        using var client = new HttpClient(new FakeHandler(_ => Respond(
            new FakeContent(null, declaredLength: null, () => new MemoryStream(new byte[21])))));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => LinkOpener.DownloadAsync(Url, client, dir.Path, 20, CancellationToken.None));

        Assert.Equal("The file is too large to download.", exception.Message);
        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
    }

    [Fact]
    public async Task ContentExactlyAtLimit_Succeeds()
    {
        using var dir = new TestDirectory();
        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
        using var client = new HttpClient(new FakeHandler(_ => Respond(
            new FakeContent(payload.Length, declaredLength: payload.Length, () => new MemoryStream(payload)))));

        var path = await LinkOpener.DownloadAsync(Url, client, dir.Path, payload.Length, CancellationToken.None);

        Assert.Equal(Path.Combine(dir.Path, "report.pdf"), path);
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFileSystemEntries(dir.Path));
    }

    [Fact]
    public async Task UnknownLengthExactlyAtLimit_Succeeds()
    {
        using var dir = new TestDirectory();
        var payload = new byte[16];
        using var client = new HttpClient(new FakeHandler(_ => Respond(
            new FakeContent(null, declaredLength: null, () => new MemoryStream(payload)))));

        var path = await LinkOpener.DownloadAsync(Url, client, dir.Path, payload.Length, CancellationToken.None);

        Assert.Equal(Path.Combine(dir.Path, "report.pdf"), path);
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
    }

    // ---------------------------------------------------------------------
    // Failure cleanup
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MidStreamFailure_RemovesPartialFileAndDisposesStream()
    {
        using var dir = new TestDirectory();
        var stream = new FailingStream(new byte[] { 1, 2, 3, 4, 5 }, new IOException("stream broke"));
        using var client = new HttpClient(new FakeHandler(_ => Respond(
            new FakeContent(null, declaredLength: null, () => stream))));

        var exception = await Assert.ThrowsAsync<IOException>(
            () => LinkOpener.DownloadAsync(Url, client, dir.Path, 1024, CancellationToken.None));

        Assert.Equal("stream broke", exception.Message);
        Assert.True(stream.IsDisposed);
        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
    }

    [Fact]
    public async Task PreCanceledToken_ThrowsAndLeavesNoFile()
    {
        using var dir = new TestDirectory();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var client = new HttpClient(new FakeHandler(_ => Respond(
            new FakeContent(4, declaredLength: 4, () => new MemoryStream(new byte[4])))));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => LinkOpener.DownloadAsync(Url, client, dir.Path, 1024, cts.Token));

        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
    }

    [Fact]
    public async Task InvalidUrl_IsRejected()
    {
        using var dir = new TestDirectory();
        using var client = new HttpClient(new FakeHandler(_ => throw new InvalidOperationException("no request expected")));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => LinkOpener.DownloadAsync("file:///C:/secret.txt", client, dir.Path, 1024, CancellationToken.None));

        Assert.Equal("Only http/https links can be downloaded.", exception.Message);
        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
    }

    // ---------------------------------------------------------------------
    // Existing files and suffix naming
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ExistingFile_IsPreservedAndNewFileGetsNextSuffix()
    {
        using var dir = new TestDirectory();
        var existing = Path.Combine(dir.Path, "report.pdf");
        await File.WriteAllTextAsync(existing, "original");
        var payload = new byte[] { 9, 8, 7 };
        using var client = new HttpClient(new FakeHandler(_ => Respond(
            new FakeContent(payload.Length, declaredLength: payload.Length, () => new MemoryStream(payload)))));

        var path = await LinkOpener.DownloadAsync(Url, client, dir.Path, 1024, CancellationToken.None);

        Assert.Equal(Path.Combine(dir.Path, "report (1).pdf"), path);
        Assert.Equal("original", await File.ReadAllTextAsync(existing));
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task MultipleClashes_CreateNextNumericSuffix()
    {
        using var dir = new TestDirectory();
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "report.pdf"), "original");
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "report (1).pdf"), "second");
        var payload = new byte[] { 9, 8, 7 };
        using var client = new HttpClient(new FakeHandler(_ => Respond(
            new FakeContent(payload.Length, declaredLength: payload.Length, () => new MemoryStream(payload)))));

        var path = await LinkOpener.DownloadAsync(Url, client, dir.Path, 1024, CancellationToken.None);

        Assert.Equal(Path.Combine(dir.Path, "report (2).pdf"), path);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(dir.Path, "report.pdf")));
        Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(dir.Path, "report (1).pdf")));
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
    }

    // ---------------------------------------------------------------------
    // Fakes
    // ---------------------------------------------------------------------

    private static HttpResponseMessage Respond(HttpContent content) =>
        new(HttpStatusCode.OK) { Content = content };

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(_responder(request));
        }
    }

    /// <summary>Streams the given source directly so tests control declared length and failures.</summary>
    private sealed class FakeContent : HttpContent
    {
        private readonly Func<Stream> _streamFactory;
        private readonly long? _computedLength;

        public FakeContent(long? computedLength, long? declaredLength, Func<Stream> streamFactory)
        {
            _computedLength = computedLength;
            _streamFactory = streamFactory;
            if (declaredLength is long length) Headers.ContentLength = length;
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_streamFactory());

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            if (_computedLength is long value)
            {
                length = value;
                return true;
            }

            length = 0;
            return false;
        }
    }

    /// <summary>Emits a prefix, then throws the configured exception and records disposal.</summary>
    private sealed class FailingStream : Stream
    {
        private readonly byte[] _prefix;
        private readonly Exception _failure;
        private int _position;

        public FailingStream(byte[] prefix, Exception failure)
        {
            _prefix = prefix;
            _failure = failure;
        }

        public bool IsDisposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position < _prefix.Length)
            {
                var count = Math.Min(buffer.Length, _prefix.Length - _position);
                _prefix.AsSpan(_position, count).CopyTo(buffer.Span);
                _position += count;
                return ValueTask.FromResult(count);
            }

            throw _failure;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
