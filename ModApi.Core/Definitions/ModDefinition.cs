using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ModApi.Core;

public sealed record ModDefinition(string DirectoryPath, ModMetaData MetaData)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public static ModDefinition Load(string directory, int maxManifestBytes = 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxManifestBytes);
        var root = Path.GetFullPath(directory);
        var path = Path.Combine(root, "mod_info.json");
        try
        {
            CheckPath(root, "mod_info.json");
            using var stream = File.OpenRead(path);
            if (stream.Length > maxManifestBytes) throw new InvalidDataException("Manifest size limit exceeded.");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            var meta = JsonSerializer.Deserialize<ModMetaData>(bytes, Json)
                ?? throw new InvalidDataException("Expected a manifest object.");
            var mod = new ModDefinition(root, meta);
            mod.Validate();
            return mod;
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"{path}: {ex.Message}", ex);
        }
    }

    private void Validate()
    {
        var m = MetaData;
        ValidateId(m.Id, "id");
        ParseVersion(m.Version, "version");
        if (m.ApiVersion != 1) throw new InvalidDataException($"Unsupported apiVersion: {m.ApiVersion}.");
        if (m.ContentOnly)
        {
            if (m.Language != null || m.EntryPoints != null)
                throw new InvalidDataException("contentOnly forbids language and entryPoints.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(m.Language)) throw new InvalidDataException("Missing language.");
            if (m.EntryPoints is not { } entries || entries == new ModEntryPoints())
                throw new InvalidDataException("Missing entryPoints.");
            ValidateEntry("shared", entries.Shared);
            ValidateEntry("client", entries.Client);
            ValidateEntry("server", entries.Server);
        }

        if (m.Dependencies == null) return;
        foreach (var side in Enum.GetValues<ExecutionSide>())
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dep in m.Dependencies.For(side))
            {
                if (dep == null) throw new InvalidDataException($"dependencies ({side}): null entry.");
                ValidateId(dep.Id, "dependencies.id");
                var field = $"dependencies ({side}): {m.Id} -> {dep.Id}";
                if (dep.Id == m.Id || !ids.Add(dep.Id)) throw new InvalidDataException($"{field}: self or duplicate dependency.");
                var min = ParseVersion(dep.MinVersion ?? "0.0.0", field + ".minVersion");
                if (dep.MaxVersionExclusive != null && min >= ParseVersion(dep.MaxVersionExclusive, field + ".maxVersionExclusive"))
                    throw new InvalidDataException($"{field}: empty version range.");
            }
        }
    }

    private static void ValidateId(string id, string field)
    {
        if (!Regex.IsMatch(id, @"\A[a-z][a-z0-9_-]*(\.[a-z][a-z0-9_-]*)*\z", RegexOptions.NonBacktracking))
            throw new InvalidDataException($"Invalid {field}: '{id}'.");
    }

    private static Version ParseVersion(string text, string field)
    {
        if (!Regex.IsMatch(text, @"\A[0-9]+\.[0-9]+\.[0-9]+\z") || !Version.TryParse(text, out var version))
            throw new InvalidDataException($"Invalid {field}: '{text}', expected MAJOR.MINOR.PATCH.");
        return version;
    }

    private void ValidateEntry(string scope, string? path)
    {
        if (path == null) return;
        if (!path.StartsWith($"scripts/{scope}/", StringComparison.Ordinal) || path.Contains('\\') || path.Contains(':') ||
            path.Split('/').Any(s => string.IsNullOrWhiteSpace(s) || s.EndsWith('.') || s.EndsWith(' ') || s.Contains('\0')))
            throw new InvalidDataException($"Invalid entryPoints.{scope}: '{path}'.");
    }

    internal void CheckEntries(ExecutionSide side)
    {
        if (MetaData.EntryPoints == null) return;
        foreach (var path in MetaData.EntryPoints.For(side)) CheckPath(DirectoryPath, path);
    }

    private static readonly System.Text.UTF8Encoding Utf8 = new(false, true);
    internal const int MaxScriptBytes = 8 * 1024 * 1024;

    public async ValueTask<ScriptSource> ReadEntryAsync(ExecutionSide side, string relative, CancellationToken cancellationToken = default)
        => (await ReadEntryAsync(side, relative, MaxScriptBytes, cancellationToken)).Source;

    internal async ValueTask<(ScriptSource Source, int Size)> ReadEntryAsync(ExecutionSide side, string relative,
        int remaining, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(side) || MetaData.EntryPoints?.For(side).Contains(relative, StringComparer.Ordinal) != true)
            throw new InvalidDataException($"Not a declared {side} entry point: {relative}.");
        ValidateEntry(relative == MetaData.EntryPoints.Shared ? "shared" : side == ExecutionSide.Client ? "client" : "server", relative);
        CheckPath(DirectoryPath, relative);
        using var stream = File.OpenRead(Path.Combine(DirectoryPath, relative));
        long length = stream.Length;
        if (length > remaining) throw new InvalidDataException($"{MetaData.Id}: {relative} exceeds the script size limit.");
        var data = new byte[(int)length];
        await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
        if (stream.Length != length) throw new InvalidDataException($"Script changed while reading: {relative}.");
        int offset = data.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        return (new ScriptSource(relative, Utf8.GetString(data, offset, data.Length - offset)), data.Length);
    }

    private static void CheckPath(string root, string relative)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Linked mod directory: {root}.");
        if (!File.Exists(Path.Combine(root, relative))) throw new InvalidDataException($"Missing file: {relative}.");
        var path = root;
        foreach (var segment in relative.Split('/'))
        {
            path = Path.Combine(path, segment);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Links are not allowed: {relative}.");
        }
    }
}
