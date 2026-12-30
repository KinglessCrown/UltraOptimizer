using System.IO.Compression;
using System.Text;
using Mono.Cecil;

namespace ModContractVerifier;

internal sealed class LoadedTmod : IDisposable
{
    public required string FilePath { get; init; }
    public required string ModName { get; init; }
    public required string ModVersion { get; init; }
    public required string TmlVersion { get; init; }
    public required List<AssemblyDefinition> Assemblies { get; init; }
    public required List<MemoryStream> BackingStreams { get; init; }

    public void Dispose()
    {
        foreach (AssemblyDefinition asm in Assemblies)
        {
            asm.Dispose();
        }
        Assemblies.Clear();
        foreach (MemoryStream ms in BackingStreams)
        {
            ms.Dispose();
        }
        BackingStreams.Clear();
    }
}

internal readonly record struct TmodHeaderInfo(string FilePath, string ModName, string ModVersion, string TmlVersion);

internal static class TmodReader
{
    private sealed record TmodEntry(string Name, int UncompressedLength, int CompressedLength);

    public static TmodHeaderInfo ReadHeader(string tmodPath)
    {
        using FileStream fs = File.OpenRead(tmodPath);
        using BinaryReader br = new(fs, Encoding.UTF8, leaveOpen: false);
        (string tmlVersion, string modName, string modVersion, _) = ReadPreamble(br, tmodPath);
        return new TmodHeaderInfo(tmodPath, modName, modVersion, tmlVersion);
    }

    public static LoadedTmod LoadAssemblies(string tmodPath)
    {
        using FileStream fs = File.OpenRead(tmodPath);
        using BinaryReader br = new(fs, Encoding.UTF8, leaveOpen: false);
        (string tmlVersion, string modName, string modVersion, List<TmodEntry> entries) = ReadPreamble(br, tmodPath);

        string mainDllName = modName + ".dll";
        List<AssemblyDefinition> assemblies = new();
        List<MemoryStream> streams = new();
        List<string> loadNotes = new();

        try
        {
            foreach (TmodEntry entry in entries)
            {
                bool isMainDll = entry.Name.Equals(mainDllName, StringComparison.OrdinalIgnoreCase);
                bool isEmbeddedLibDll = entry.Name.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
                    && entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

                if (!isMainDll && !isEmbeddedLibDll)
                {
                    SkipBytes(fs, entry.CompressedLength);
                    continue;
                }

                byte[] rawBytes = br.ReadBytes(entry.CompressedLength);
                if (rawBytes.Length != entry.CompressedLength)
                    throw new InvalidDataException($"Unexpected EOF reading entry '{entry.Name}' in '{tmodPath}'.");

                byte[] payload;
                if (entry.CompressedLength != entry.UncompressedLength)
                {
                    using MemoryStream compStream = new(rawBytes, writable: false);
                    using DeflateStream deflate = new(compStream, CompressionMode.Decompress);
                    payload = new byte[entry.UncompressedLength];
                    int offset = 0;
                    while (offset < payload.Length)
                    {
                        int read = deflate.Read(payload, offset, payload.Length - offset);
                        if (read <= 0)
                            break;
                        offset += read;
                    }
                    if (offset != payload.Length)
                        throw new InvalidDataException($"Decompressed {offset} bytes, expected {payload.Length} for '{entry.Name}' in '{tmodPath}'.");
                }
                else
                {
                    payload = rawBytes;
                }

                MemoryStream? asmStream = null;
                try
                {
                    // Keep stream open until LoadedTmod.Dispose so ReadingMode.Deferred can read IL bodies lazily
                    // without eagerly resolving external Terraria/tModLoader custom attribute enum types.
                    asmStream = new MemoryStream(payload, writable: false);
                    ReaderParameters readerParams = new()
                    {
                        InMemory = true,
                        ReadingMode = ReadingMode.Deferred,
                        ReadSymbols = false,
                    };
                    AssemblyDefinition asm = AssemblyDefinition.ReadAssembly(asmStream, readerParams);
                    streams.Add(asmStream);
                    asmStream = null;
                    if (isMainDll)
                        assemblies.Insert(0, asm);
                    else
                        assemblies.Add(asm);
                }
                catch (Exception ex) when (isEmbeddedLibDll)
                {
                    asmStream?.Dispose();
                    // Ignore native/unmanaged DLLs placed under lib/.
                    loadNotes.Add($"{entry.Name}: {ex.Message}");
                }
                catch
                {
                    asmStream?.Dispose();
                    throw;
                }
            }

            if (assemblies.Count == 0)
            {
                string extra = loadNotes.Count > 0 ? $" (skipped libs: {string.Join("; ", loadNotes)})" : "";
                throw new InvalidDataException($"No managed assemblies found inside '{tmodPath}' for mod '{modName}'{extra}.");
            }

            return new LoadedTmod
            {
                FilePath = tmodPath,
                ModName = modName,
                ModVersion = modVersion,
                TmlVersion = tmlVersion,
                Assemblies = assemblies,
                BackingStreams = streams,
            };
        }
        catch
        {
            foreach (AssemblyDefinition asm in assemblies)
                asm.Dispose();
            foreach (MemoryStream ms in streams)
                ms.Dispose();
            throw;
        }
    }

    private static (string TmlVersion, string ModName, string ModVersion, List<TmodEntry> Entries) ReadPreamble(
        BinaryReader br,
        string tmodPath)
    {
        byte[] magic = br.ReadBytes(4);
        if (magic.Length < 4 || magic[0] != (byte)'T' || magic[1] != (byte)'M' || magic[2] != (byte)'O' || magic[3] != (byte)'D')
            throw new InvalidDataException($"'{tmodPath}' does not have a valid TMOD header.");

        string tmlVersion = br.ReadString();
        // 20-byte SHA-1 hash + 256-byte signature + 4-byte data length.
        byte[] headerMeta = br.ReadBytes(20 + 256 + 4);
        if (headerMeta.Length < 280)
            throw new InvalidDataException($"'{tmodPath}' is truncated in TMOD metadata header.");

        string modName = br.ReadString();
        string modVersion = br.ReadString();
        int fileCount = br.ReadInt32();
        if (fileCount < 0 || fileCount > 500_000)
            throw new InvalidDataException($"Invalid fileCount {fileCount} in '{tmodPath}'.");

        List<TmodEntry> entries = new(fileCount);
        for (int i = 0; i < fileCount; i++)
        {
            string name = br.ReadString();
            int uncompressedLen = br.ReadInt32();
            int compressedLen = br.ReadInt32();
            if (uncompressedLen < 0 || compressedLen < 0)
                throw new InvalidDataException($"Negative entry length for '{name}' in '{tmodPath}'.");
            entries.Add(new TmodEntry(name, uncompressedLen, compressedLen));
        }

        return (tmlVersion, modName, modVersion, entries);
    }

    private static void SkipBytes(Stream stream, int count)
    {
        if (count <= 0)
            return;
        if (stream.CanSeek)
        {
            stream.Seek(count, SeekOrigin.Current);
            return;
        }
        byte[] buf = new byte[Math.Min(count, 8192)];
        int remaining = count;
        while (remaining > 0)
        {
            int n = stream.Read(buf, 0, Math.Min(buf.Length, remaining));
            if (n <= 0)
                throw new EndOfStreamException();
            remaining -= n;
        }
    }
}
