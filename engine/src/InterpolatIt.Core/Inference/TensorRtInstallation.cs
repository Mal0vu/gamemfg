using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace InterpolatIt.Core.Inference;

/// <summary>
/// The TensorRT libraries in a portable folder. NVIDIA's license does not let an application pass on the compiler
/// parts, so each user fetches them from NVIDIA's own package server. Only the files for the installed GPU
/// generation are read out of the (much larger) package, and each one must match its pinned hash.
/// </summary>
public static class TensorRtInstallation
{
    public const string Version = "10.14.1.48";
    private const string License = "LICENSE.txt";
    private static readonly Uri Package = new(
        $"https://pypi.nvidia.com/tensorrt-cu12-libs/tensorrt_cu12_libs-{Version}-py2.py3-none-win_amd64.whl");

    private sealed record Item(string Name, string Entry, long Bytes, long CompressedBytes, string Sha256);

    private static Item Library(string name, long bytes, long compressed, string hash) => new(name, "tensorrt_libs/" + name, bytes, compressed, hash);

    private static readonly Item[] Common =
    [
        new(License, $"tensorrt_cu12_libs-{Version}.dist-info/LICENSE.txt", 47141, 14742, "c86915fd95bbefbdda3135aace3e6ad6b4612846dcbdbc5d2f5a38b139dd88b4"),
        Library("nvonnxparser_10.dll", 3069040, 1268605, "702a9de2a4282a4e08875a31f6e08256c2dbb11ed7f054f38cbdd746e52a14d8"),
        Library("nvinfer_10.dll", 432108144, 222285392, "19add82021f3e5e84eb4c85bf3fc56137bc8fc4932ba1baa694285a7ee27bf80"),
    ];

    private static Item? Builder(int capability) => capability switch
    {
        75 => Library("nvinfer_builder_resource_sm75_10.dll", 157635696, 97767097, "92a1928ff0715a8eca415cba4c39dd58e82abf168761c16c88c092e521523be8"),
        86 => Library("nvinfer_builder_resource_sm86_10.dll", 241579120, 159100432, "737215fac9588a6ece597f5b92f98d8bc77969b39262c089de37d1152891e695"),
        89 => Library("nvinfer_builder_resource_sm89_10.dll", 254356592, 169031186, "cdfce4cdf09b3c1841df90769d75433628848eb26a4cf4737049354a3c2338a7"),
        120 => Library("nvinfer_builder_resource_sm120_10.dll", 377526896, 258671244, "ea3484d2744378fee2cb5b106a6003a85d6fcd3ab6b4061958f16425be73f2be"),
        _ => null,
    };

    internal static string? BuilderLibrary(int capability) => Builder(capability)?.Name;

    /// <summary>Compute capability of an adapter TensorRT supports (75 Turing, 86 Ampere, 89 Ada, 120 Blackwell), or null.</summary>
    public static int? SupportedCapability(long adapterLuid)
        => Cuda.FindDevice(adapterLuid) is (_, int capability) && Builder(capability) is not null ? capability : null;

    public static long DownloadBytes(int capability) => Common.Append(Builder(capability)!).Sum(item => item.CompressedBytes);

    public static bool IsInstalled(string directory, int capability) => Builder(capability) is Item builder
        && Common.Append(builder).All(item => new FileInfo(Path.Combine(directory, item.Name)) is { Exists: true } file && file.Length == item.Bytes);

    /// <summary>Fetches the missing files. A file appears under its final name only after its hash was verified.</summary>
    public static async Task InstallAsync(string directory, int capability, IProgress<double>? progress, CancellationToken cancel)
    {
        var builder = Builder(capability) ?? throw new NotSupportedException("TensorRT does not support this GPU.");
        Directory.CreateDirectory(directory);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, Package), cancel);
        head.EnsureSuccessStatusCode();
        long length = head.Content.Headers.ContentLength ?? throw new IOException("The package server did not report a size.");
        await using var remote = new RangeStream(http, Package, length, cancel);
        await Task.Run(() => Extract(remote, directory, [.. Common, builder], progress, cancel), cancel);
    }

    private static void Extract(Stream package, string directory, Item[] items, IProgress<double>? progress, CancellationToken cancel)
    {
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        long total = items.Sum(item => item.Bytes), done = 0;
        var buffer = new byte[1 << 20];
        foreach (var item in items)
        {
            string target = Path.Combine(directory, item.Name);
            if (new FileInfo(target) is { Exists: true } existing && existing.Length == item.Bytes) { done += item.Bytes; continue; }
            string staged = target + ".partial";
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (var from = (archive.GetEntry(item.Entry) ?? throw new InvalidDataException($"{item.Name} is missing from the package.")).Open())
                using (var to = File.Create(staged))
                {
                    for (int read; (read = from.Read(buffer)) > 0;)
                    {
                        cancel.ThrowIfCancellationRequested();
                        hash.AppendData(buffer, 0, read);
                        to.Write(buffer, 0, read);
                        done += read;
                        progress?.Report((double)done / total);
                    }
                }
                if (!Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(item.Sha256, StringComparison.Ordinal))
                    throw new InvalidDataException($"{item.Name} did not match its expected hash.");
                File.Move(staged, target, overwrite: true);
            }
            finally { File.Delete(staged); }
        }
    }

    /// <summary>A remote file as a seekable stream. Reading on continues one response, seeking starts another.</summary>
    private sealed class RangeStream(HttpClient http, Uri address, long length, CancellationToken cancel) : Stream
    {
        private HttpResponseMessage? _response;
        private Stream? _body;
        private long _position, _bodyPosition;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            cancel.ThrowIfCancellationRequested();
            if (_position >= length || buffer.IsEmpty) return 0;
            if (_body is null || _bodyPosition != _position)
            {
                Close(ref _response, ref _body);
                var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.Range = new RangeHeaderValue(_position, null);
                _response = http.Send(request, HttpCompletionOption.ResponseHeadersRead, cancel);
                _response.EnsureSuccessStatusCode();
                if (_response.StatusCode != System.Net.HttpStatusCode.PartialContent) throw new IOException("The package server does not support partial downloads.");
                _body = _response.Content.ReadAsStream(cancel);
                _bodyPosition = _position;
            }
            // Asynchronous underneath so that cancelling also ends a stalled connection.
            byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                int read = _body.ReadAsync(rented.AsMemory(0, buffer.Length), cancel).AsTask().GetAwaiter().GetResult();
                if (read == 0) throw new EndOfStreamException("The download ended early.");
                rented.AsSpan(0, read).CopyTo(buffer);
                _position += read;
                _bodyPosition += read;
                return read;
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(rented); }
        }

        private static void Close(ref HttpResponseMessage? response, ref Stream? body)
        {
            body?.Dispose();
            response?.Dispose();
            body = null;
            response = null;
        }

        public override long Seek(long offset, SeekOrigin origin) => _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => length + offset,
        };

        protected override void Dispose(bool disposing)
        {
            if (disposing) Close(ref _response, ref _body);
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => _position = value; }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
