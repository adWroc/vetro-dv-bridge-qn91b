using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace DvBridge
{
    internal interface IRangeReadableSource : IDisposable
    {
        long Length { get; }
        bool SupportsRange { get; }
        int ReadAt(long offset, byte[] buffer, int count);
        Stream OpenStreamAt(long offset);
    }

    internal sealed class StreamRangeSource : IRangeReadableSource
    {
        private readonly Stream _stream;
        private readonly bool _leaveOpen;

        public StreamRangeSource(Stream stream, bool leaveOpen = true)
        {
            _stream = stream;
            _leaveOpen = leaveOpen;
            Length = stream.CanSeek ? stream.Length : -1;
            SupportsRange = stream.CanSeek;
        }

        public long Length { get; }
        public bool SupportsRange { get; }

        public int ReadAt(long offset, byte[] buffer, int count)
        {
            if (!_stream.CanSeek) throw new NotSupportedException("Underlying stream is not seekable.");
            if (offset < 0 || (Length >= 0 && offset >= Length)) return 0;
            _stream.Position = offset;
            int total = 0;
            while (total < count)
            {
                int n = _stream.Read(buffer, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        public Stream OpenStreamAt(long offset)
        {
            if (_stream.CanSeek && offset >= 0) _stream.Position = offset;
            return new NonClosingStreamView(_stream);
        }

        public void Dispose()
        {
            if (!_leaveOpen) _stream.Dispose();
        }
    }

    internal sealed class NonClosingStreamView : Stream
    {
        private readonly Stream _inner;
        public NonClosingStreamView(Stream inner) => _inner = inner;
        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal sealed class HttpRangeSource : IRangeReadableSource
    {
        private readonly HttpClient _http;
        private readonly Uri _uri;
        private readonly string? _userAgent;

        public long Length { get; }
        public bool SupportsRange { get; }

        public HttpRangeSource(HttpClient http, Uri uri, string? userAgent = null)
        {
            _http = http;
            _uri = uri;
            _userAgent = userAgent;

            long len = -1;
            bool rangeOk = false;
            try
            {
                using var headReq = new HttpRequestMessage(HttpMethod.Head, uri);
                if (!string.IsNullOrEmpty(userAgent)) headReq.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                using var headResp = http.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                if (headResp.IsSuccessStatusCode)
                {
                    if (headResp.Content.Headers.ContentLength.HasValue)
                        len = headResp.Content.Headers.ContentLength.Value;
                    foreach (var v in headResp.Headers.AcceptRanges)
                    {
                        if (string.Equals(v, "bytes", StringComparison.OrdinalIgnoreCase)) rangeOk = true;
                    }
                }
            }
            catch { }

            if (len < 0 || !rangeOk)
            {
                try
                {
                    using var probeReq = new HttpRequestMessage(HttpMethod.Get, uri);
                    probeReq.Headers.Range = new RangeHeaderValue(0, 0);
                    if (!string.IsNullOrEmpty(userAgent)) probeReq.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                    using var probeResp = http.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                    if (probeResp.StatusCode == HttpStatusCode.PartialContent)
                    {
                        rangeOk = true;
                        if (probeResp.Content.Headers.ContentRange?.Length is long crLen)
                            len = crLen;
                    }
                    else if (probeResp.Content.Headers.ContentLength.HasValue)
                    {
                        len = probeResp.Content.Headers.ContentLength.Value;
                    }
                }
                catch { }
            }

            Length = len;
            SupportsRange = rangeOk;
        }

        public int ReadAt(long offset, byte[] buffer, int count)
        {
            if (count <= 0) return 0;
            if (Length >= 0 && offset >= Length) return 0;

            long end = offset + count - 1;
            if (Length >= 0 && end >= Length) end = Length - 1;

            using var req = new HttpRequestMessage(HttpMethod.Get, _uri);
            req.Headers.Range = new RangeHeaderValue(offset, end);
            if (!string.IsNullOrEmpty(_userAgent)) req.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            using var resp = _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
                throw new IOException($"Upstream HTTP {(int)resp.StatusCode} reading range {offset}-{end}");

            using var s = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buffer, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        public Stream OpenStreamAt(long offset)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, _uri);
            if (offset > 0) req.Headers.Range = new RangeHeaderValue(offset, null);
            if (!string.IsNullOrEmpty(_userAgent)) req.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            var resp = _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
            {
                resp.Dispose();
                req.Dispose();
                throw new IOException($"Upstream HTTP {(int)resp.StatusCode} opening stream at {offset}");
            }
            var inner = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            return new HttpResponseOwnedStream(req, resp, inner);
        }

        public void Dispose() { }

        private sealed class HttpResponseOwnedStream : Stream
        {
            private readonly HttpRequestMessage _req;
            private readonly HttpResponseMessage _resp;
            private readonly Stream _inner;
            public HttpResponseOwnedStream(HttpRequestMessage req, HttpResponseMessage resp, Stream inner)
            {
                _req = req; _resp = resp; _inner = inner;
            }
            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try { _inner.Dispose(); } catch { }
                    try { _resp.Dispose(); } catch { }
                    try { _req.Dispose(); } catch { }
                }
                base.Dispose(disposing);
            }
        }
    }
}
