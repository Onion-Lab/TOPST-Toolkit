using System.Buffers.Binary;
using System.Text;

namespace TopstToolkit.Core.Board;

/// <summary>
/// What a 64-bit little-endian ELF file (an AArch64 library or program) asks of the dynamic loader: its own name
/// (<c>DT_SONAME</c>), the libraries it needs (<c>DT_NEEDED</c>), the symbol versions it needs from each
/// (<c>.gnu.version_r</c>, e.g. <c>libc.so.6</c> → <c>GLIBC_2.34</c>) and the versions it defines itself
/// (<c>.gnu.version_d</c>). Read from the section headers, which stripped libraries keep.
/// </summary>
public sealed class ElfLibrary
{
    public const ushort MachineAArch64 = 183;

    public ushort Type { get; private init; }
    public ushort Machine { get; private init; }
    public string? SoName { get; private init; }
    public IReadOnlyList<string> Needed { get; private init; } = [];
    /// <summary>Needed library → the symbol versions needed from it.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> VersionsNeeded { get; private init; } = new Dictionary<string, IReadOnlyList<string>>();
    /// <summary>The symbol versions this file defines (its own name first, then e.g. <c>GLIBC_2.17</c> … <c>GLIBC_2.35</c>).</summary>
    public IReadOnlyList<string> VersionsDefined { get; private init; } = [];

    public bool IsAArch64 => Machine == MachineAArch64;
    /// <summary>A shared library or a position-independent program (both ET_DYN), or a plain program (ET_EXEC).</summary>
    public bool IsLoadable => Type is 2 or 3;

    /// <summary>The first bytes of an ELF file.</summary>
    public static bool LooksLikeElf(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0x7F && data[1] == (byte)'E' && data[2] == (byte)'L' && data[3] == (byte)'F';

    /// <summary>Null when the bytes are not a 64-bit little-endian ELF file or its sections do not add up.</summary>
    public static ElfLibrary? TryParse(byte[] data)
    {
        try
        {
            return Parse(data);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or InvalidDataException or OverflowException)
        {
            return null;
        }
    }

    private static ElfLibrary? Parse(byte[] data)
    {
        if (!LooksLikeElf(data) || data.Length < 64 || data[4] != 2 || data[5] != 1)
            return null;
        ushort U16(long at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(checked((int)at), 2));
        uint U32(long at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(checked((int)at), 4));
        ulong U64(long at) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(checked((int)at), 8));

        var type = U16(16);
        var machine = U16(18);
        var shoff = (long)U64(40);
        var shentsize = U16(58);
        var shnum = U16(60);
        // no section headers at all (sstrip): nothing more to read; headers past the end: a cut file
        if (shoff <= 0 || shnum == 0)
            return new ElfLibrary { Type = type, Machine = machine };
        if (shentsize < 64 || shoff + (long)shentsize * shnum > data.Length)
            return null;

        var sections = new (uint Type, long Offset, long Size, uint Link, uint Info)[shnum];
        for (var i = 0; i < shnum; i++)
        {
            var at = shoff + (long)i * shentsize;
            sections[i] = (U32(at + 4), (long)U64(at + 24), (long)U64(at + 32), U32(at + 40), U32(at + 44));
            if (sections[i].Type != 8 /* SHT_NOBITS */ && sections[i].Offset + sections[i].Size > data.Length)
                throw new InvalidDataException("section past the end of the file");
        }

        string Str(int section, long offset)
        {
            var (_, start, size, _, _) = sections[section];
            if (offset < 0 || offset >= size)
                throw new InvalidDataException("string past its table");
            var from = start + offset;
            var end = from;
            while (end < start + size && data[end] != 0)
                end++;
            return Encoding.ASCII.GetString(data, (int)from, (int)(end - from));
        }

        string? soName = null;
        var needed = new List<string>();
        var versionsNeeded = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var versionsDefined = new List<string>();
        for (var i = 0; i < shnum; i++)
        {
            var s = sections[i];
            switch (s.Type)
            {
                case 6: // SHT_DYNAMIC: tag, value pairs; strings in the section it links to
                    for (var at = s.Offset; at + 16 <= s.Offset + s.Size; at += 16)
                    {
                        var tag = (long)U64(at);
                        var value = (long)U64(at + 8);
                        if (tag == 0)
                            break;
                        if (tag == 1)
                            needed.Add(Str((int)s.Link, value));
                        else if (tag == 14)
                            soName = Str((int)s.Link, value);
                    }
                    break;
                case 0x6ffffffe: // SHT_GNU_verneed: Elf64_Verneed (file) → Elf64_Vernaux (versions)
                {
                    var at = s.Offset;
                    for (var n = 0; n < s.Info && at + 16 <= s.Offset + s.Size; n++)
                    {
                        var count = U16(at + 2);
                        var file = Str((int)s.Link, U32(at + 4));
                        var aux = at + U32(at + 8);
                        var names = new List<string>();
                        for (var k = 0; k < count && aux + 16 <= s.Offset + s.Size; k++)
                        {
                            names.Add(Str((int)s.Link, U32(aux + 8)));
                            var nextAux = U32(aux + 12);
                            if (nextAux == 0)
                                break;
                            aux += nextAux;
                        }
                        versionsNeeded[file] = names;
                        var next = U32(at + 12);
                        if (next == 0)
                            break;
                        at += next;
                    }
                    break;
                }
                case 0x6ffffffd: // SHT_GNU_verdef: Elf64_Verdef → the first Elf64_Verdaux names it
                {
                    var at = s.Offset;
                    for (var n = 0; n < s.Info && at + 20 <= s.Offset + s.Size; n++)
                    {
                        var aux = at + U32(at + 12);
                        if (aux + 8 <= s.Offset + s.Size)
                            versionsDefined.Add(Str((int)s.Link, U32(aux)));
                        var next = U32(at + 16);
                        if (next == 0)
                            break;
                        at += next;
                    }
                    break;
                }
            }
        }
        return new ElfLibrary
        {
            Type = type, Machine = machine, SoName = soName, Needed = needed,
            VersionsNeeded = versionsNeeded, VersionsDefined = versionsDefined,
        };
    }

    /// <summary>
    /// The newest of a family of versions: <c>GLIBC_</c> with <c>GLIBC_2.17</c>, <c>GLIBC_2.34</c> → <c>2.34</c>.
    /// Versions compare number by number (<c>3.4.9</c> &lt; <c>3.4.29</c>). Null when there is none.
    /// </summary>
    public static Version? Newest(IEnumerable<string> versions, string prefix)
    {
        Version? best = null;
        foreach (var v in versions)
            if (v.StartsWith(prefix, StringComparison.Ordinal) && TryVersion(v[prefix.Length..], out var parsed) && (best is null || parsed > best))
                best = parsed;
        return best;
    }

    private static bool TryVersion(string text, out Version version)
    {
        // Version needs at least two parts
        return Version.TryParse(text.Contains('.') ? text : text + ".0", out version!);
    }
}
