#if !SERVER_ONLY
using System.Security.Cryptography;
using System.Text.Json;
using Karpik.Content.Core;
using Karpik.Content.Runtime;
using Karpik.Engine.Core.FileSystem;
using ModApi.Core.Services;
using AssetRef = ModApi.Core.Services.AssetRef;

[ModApi.Core.Services.ModApi("audio")]
internal interface IAudio
{
    void Play([AssetKind("sound")] AssetRef sound, int x, int y);
    [ModIgnore] void Shutdown();
}

[ModApi.Core.Services.ModApi("particles")]
internal interface IParticles
{
    void Spawn([AssetKind("effect")] AssetRef effect, int x, int y);
}

// Headless client: collect audio and particle commands instead of opening devices.
internal sealed class FireMedia : IAudio, IParticles, IAsyncDisposable
{
    private readonly ContentRegistry _content;
    private readonly Dictionary<string, ContentManifestEntry> _entries;
    private readonly string _root;
    public readonly List<(int X, int Y, int Samples)> Sounds = [];
    public readonly List<(int X, int Y, string Color)> Flashes = [];

    public FireMedia(string root)
    {
        _root = root;
        var package = Package();
        _entries = package.Manifest.Entries.ToDictionary(e => e.LogicalName);
        _content = new ContentRegistry(new PhysicalFileSystem(), package.Store, deferredStartup: new DeferredContentStartup());
        _content.RegisterManifest(new ContentManifest(1, []), package.Store);
        _content.CompleteStartup([package], [package.ModId]);
        foreach (var e in _entries.Values)
        {
            if (!_content.TryResolve<byte[]>(e.AssetId, out var reference)) throw new InvalidDataException(e.LogicalName);
            _content.LoadAsync(reference).GetAwaiter().GetResult();
        }
    }

    private ModContentPackage Package(byte[]? replacement = null)
    {
        var data = new Dictionary<string, byte[]>();
        ContentManifestEntry Entry(string id, string kind, string key, string file, byte[]? bytes = null)
        {
            bytes ??= File.ReadAllBytes(Path.Combine(_root, file));
            data.Add(file, bytes);
            return new(AssetId.Parse(id), kind, "fire.media:" + key, "raw", Convert.ToHexString(SHA256.HashData(bytes)), file, bytes.Length, []);
        }
        var manifest = new ContentManifest(1, [
            Entry("a1449402-2d60-4728-904e-f4d9787ec731", "sound", "audio/ignite", "audio/ignite.wav"),
            Entry("ffe17aa8-4656-405d-b5cb-304785b99921", "effect", "fx/spark", "fx/spark.json", replacement)]);
        return new ModContentPackage("fire.media", manifest, new Store(data), [], _root);
    }

    public void ReplaceSpark()
    {
        var package = Package("""{"color":"#55ccff","durationMs":160}"""u8.ToArray());
        using var update = _content.PrepareModUpdateAsync([package], [package.ModId]).GetAwaiter().GetResult();
        if (!_content.TryCommit(update)) throw new Exception("Content commit failed");
        update.Completion.GetAwaiter().GetResult();
    }

    public string? Kind(string key) => _entries.GetValueOrDefault(key)?.DeclaredType;
    private byte[] Resolve(AssetRef asset)
    {
        var entry = _entries[asset.Key];
        if (!_content.TryResolve<byte[]>(entry.AssetId, out var reference) || !_content.TryGet(reference, out var lease))
            throw new InvalidDataException(asset.Key);
        return lease.Payload;
    }
    public void Play(AssetRef sound, int x, int y)
    {
        var wav = Resolve(sound);
        if (!wav.AsSpan().StartsWith("RIFF"u8) || wav.Length <= 44) throw new InvalidDataException(sound.Key);
        Sounds.Add((x, y, (wav.Length - 44) / 2));
    }
    public void Spawn(AssetRef effect, int x, int y)
    {
        using var json = JsonDocument.Parse(Resolve(effect));
        Flashes.Add((x, y, json.RootElement.GetProperty("color").GetString()!));
    }
    public void Shutdown() => throw new Exception("Hidden method called");
    public ValueTask DisposeAsync() => _content.DisposeAsync();

    // Immutable managed bytes have no external lifetime to release.
    private sealed class Store(Dictionary<string, byte[]> data) : IContentStore, IContentStoreLifetime
    {
        public ReadOnlyMemory<byte> Get(string path) => data[path];
        public Task<ReadOnlyMemory<byte>> GetAsync(string path, CancellationToken ct = default) => Task.FromResult(Get(path));
        public void Retain() { }
        public void Release() { }
    }
}
#endif
