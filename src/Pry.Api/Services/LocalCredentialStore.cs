using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Pry.Api.Services;

/// <summary>
/// Per-user encrypted API key storage scoped strictly to the active data directory (&lt;DataDirectory&gt;/credentials.dpapi).
/// Uses Windows DPAPI (CurrentUser) so keys never appear in preferences.json, logs, API responses, or backup bundles.
/// </summary>
public sealed class LocalCredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Pry.LocalCredentialStore.v1");
    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, string>? _cache;

    public LocalCredentialStore(IConfiguration configuration)
        : this(RuntimeDescriptorService.ResolveDataDirectory(configuration))
    {
    }

    public LocalCredentialStore(string dataDirectory)
    {
        _path = Path.Combine(Path.GetFullPath(dataDirectory), "credentials.dpapi");
    }

    public string? GetApiKey(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        lock (_gate)
        {
            var map = LoadLocked();
            return map.TryGetValue(modelId, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;
        }
    }

    public bool HasApiKey(string modelId) => GetApiKey(modelId) is not null;

    public void SetApiKey(string modelId, string apiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("本机加密密钥存储当前仅支持 Windows（DPAPI）；其他平台请使用环境变量 PRY_API_KEY_*。");
        lock (_gate)
        {
            var map = LoadLocked();
            map[modelId] = apiKey.Trim();
            SaveLocked(map);
        }
    }

    public void Remove(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return;
        lock (_gate)
        {
            var map = LoadLocked();
            if (!map.Remove(modelId)) return;
            if (map.Count == 0 && File.Exists(_path))
            {
                try { File.Delete(_path); } catch { }
                _cache = map;
                return;
            }
            if (OperatingSystem.IsWindows()) SaveLocked(map);
        }
    }

    private Dictionary<string, string> LoadLocked()
    {
        if (_cache is not null) return _cache;
        var empty = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!OperatingSystem.IsWindows() || !File.Exists(_path))
        {
            _cache = empty;
            return _cache;
        }
        try
        {
            var protectedBytes = File.ReadAllBytes(_path);
            if (protectedBytes.Length == 0 || protectedBytes.Length > 256 * 1024)
            {
                _cache = empty;
                return _cache;
            }
            var plainBytes = UnprotectWindows(protectedBytes);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(plainBytes);
            _cache = parsed is null
                ? empty
                : new Dictionary<string, string>(parsed, StringComparer.Ordinal);
            return _cache;
        }
        catch
        {
            _cache = empty;
            return _cache;
        }
    }

    private void SaveLocked(Dictionary<string, string> map)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(map);
        var protectedBytes = ProtectWindows(plainBytes);
        var temp = _path + $".tmp-{Guid.NewGuid():N}";
        File.WriteAllBytes(temp, protectedBytes);
        File.Move(temp, _path, overwrite: true);
        _cache = map;
    }

    private static byte[] ProtectWindows(byte[] plain)
    {
        var inputHandle = GCHandle.Alloc(plain, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outputBlob = new DataBlob();
        try
        {
            var inputBlob = new DataBlob { Size = plain.Length, Data = inputHandle.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = Entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref inputBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob))
                throw new InvalidOperationException("无法使用 Windows DPAPI 加密本机 API 密钥。");
            var result = new byte[outputBlob.Size];
            Marshal.Copy(outputBlob.Data, result, 0, outputBlob.Size);
            return result;
        }
        finally
        {
            if (outputBlob.Data != IntPtr.Zero) LocalFree(outputBlob.Data);
            if (entropyHandle.IsAllocated) entropyHandle.Free();
            if (inputHandle.IsAllocated) inputHandle.Free();
        }
    }

    private static byte[] UnprotectWindows(byte[] protectedBytes)
    {
        var inputHandle = GCHandle.Alloc(protectedBytes, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outputBlob = new DataBlob();
        try
        {
            var inputBlob = new DataBlob { Size = protectedBytes.Length, Data = inputHandle.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = Entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref inputBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob))
                throw new InvalidOperationException("无法解密本机 API 密钥。");
            var result = new byte[outputBlob.Size];
            Marshal.Copy(outputBlob.Data, result, 0, outputBlob.Size);
            return result;
        }
        finally
        {
            if (outputBlob.Data != IntPtr.Zero) LocalFree(outputBlob.Data);
            if (entropyHandle.IsAllocated) entropyHandle.Free();
            if (inputHandle.IsAllocated) inputHandle.Free();
        }
    }

    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob optionalEntropy,
        IntPtr reserved, IntPtr promptStruct, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob optionalEntropy,
        IntPtr reserved, IntPtr promptStruct, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
