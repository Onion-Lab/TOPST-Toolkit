using System.Collections.Concurrent;
using System.Text;

namespace TopstToolkit.Engine.Parsing;

/// <summary>An output of an ONNX graph: its name and its sizes, null where the file does not fix one.</summary>
public sealed record OnnxTensorInfo(string Name, IReadOnlyList<long?> Dims)
{
    /// <summary>The sizes when every one is fixed; null otherwise.</summary>
    public IReadOnlyList<int>? FixedShape =>
        Dims.All(d => d is > 0 and <= int.MaxValue) ? Dims.Select(d => (int)d!.Value).ToList() : null;
}

/// <summary>
/// What an ONNX file says of itself without its weights: the metadata (<c>ModelProto.metadata_props</c>, field 14, where
/// exporters write what they know of the model — Ultralytics: the task, the class names, the input size) and the graph's
/// outputs (<c>GraphProto.output</c>). Every other field is passed over by its length, so a model of hundreds of MB costs
/// a few small reads.
/// </summary>
public sealed record OnnxMetadata(IReadOnlyDictionary<string, string> Props, IReadOnlyList<OnnxTensorInfo> Outputs)
{
    private const int GraphField = 7;
    private const int MetadataField = 14;
    private const int GraphOutputField = 12;
    private const int MaxEntryBytes = 4 << 20;          // one key and its value, or one output's description: far more than any exporter writes

    public static readonly OnnxMetadata Empty = new(new Dictionary<string, string>(), []);

    private static readonly ConcurrentDictionary<string, (long Bytes, DateTime Time, OnnxMetadata Read)> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the file says; <see cref="Empty"/> when it is missing or is not an ONNX file that reads. Kept while the file stays the same.</summary>
    public static OnnxMetadata Read(string path)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists)
                return Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Empty;
        }
        if (Cache.TryGetValue(info.FullName, out var known) && known.Bytes == info.Length && known.Time == info.LastWriteTimeUtc)
            return known.Read;

        OnnxMetadata read;
        try
        {
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            read = Parse(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            read = Empty;
        }
        Cache[info.FullName] = (info.Length, info.LastWriteTimeUtc, read);
        return read;
    }

    /// <summary>A serialized ModelProto. Throws <see cref="InvalidDataException"/> for bytes that are not one.</summary>
    public static OnnxMetadata Parse(Stream stream)
    {
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        var outputs = new List<OnnxTensorInfo>();
        var end = stream.Length;
        while (stream.Position < end)
        {
            var (field, wire) = Tag(stream);
            if (wire != 2)
            {
                SkipScalar(stream, wire, end);
                continue;
            }
            var length = Length(stream, end);
            if (field == GraphField)
                ReadGraphOutputs(stream, stream.Position + length, outputs);
            else if (field == MetadataField && length <= MaxEntryBytes && Pair(Bytes(stream, length)) is { Key.Length: > 0 } pair)
                props[pair.Key] = pair.Value;
            else
                stream.Seek(length, SeekOrigin.Current);
        }
        return new OnnxMetadata(props, outputs);
    }

    /// <summary>The outputs of a GraphProto that ends at <paramref name="end"/>; its nodes and weights are passed over.</summary>
    private static void ReadGraphOutputs(Stream stream, long end, List<OnnxTensorInfo> outputs)
    {
        while (stream.Position < end)
        {
            var (field, wire) = Tag(stream);
            if (wire != 2)
            {
                SkipScalar(stream, wire, end);
                continue;
            }
            var length = Length(stream, end);
            if (field == GraphOutputField && length <= MaxEntryBytes)
                outputs.Add(ValueInfo(Bytes(stream, length)));
            else
                stream.Seek(length, SeekOrigin.Current);
        }
        if (stream.Position != end)
            throw new InvalidDataException("the graph ends inside a field");
    }

    /// <summary>A ValueInfoProto: name (1) and type (2) → tensor_type (1) → shape (2) → dim (1) → dim_value (1).</summary>
    private static OnnxTensorInfo ValueInfo(byte[] bytes)
    {
        var name = "";
        List<long?> dims = [];
        foreach (var (field, value) in Fields(bytes))
        {
            if (field == 1 && value is byte[] text)
                name = Encoding.UTF8.GetString(text);
            else if (field == 2 && value is byte[] type)
                foreach (var (typeField, tensor) in Fields(type))
                    if (typeField == 1 && tensor is byte[] tensorType)
                        foreach (var (tensorField, shape) in Fields(tensorType))
                            if (tensorField == 2 && shape is byte[] shapeBytes)
                                foreach (var (shapeField, dim) in Fields(shapeBytes))
                                    if (shapeField == 1 && dim is byte[] dimBytes)
                                        dims.Add(Fields(dimBytes).Where(d => d.Field == 1 && d.Value is ulong).Select(d => (long?)(long)(ulong)d.Value).FirstOrDefault());
        }
        return new OnnxTensorInfo(name, dims);
    }

    /// <summary>A StringStringEntryProto: key (field 1) and value (field 2).</summary>
    private static (string Key, string Value)? Pair(byte[] bytes)
    {
        string key = "", value = "";
        foreach (var (field, content) in Fields(bytes))
        {
            if (content is not byte[] text)
                continue;
            if (field == 1)
                key = Encoding.UTF8.GetString(text);
            else if (field == 2)
                value = Encoding.UTF8.GetString(text);
        }
        return (key, value);
    }

    /// <summary>The fields of a small message: numbers (varint) as ulong, length-delimited ones as their bytes, fixed ones skipped.</summary>
    private static List<(long Field, object Value)> Fields(byte[] bytes)
    {
        var fields = new List<(long, object)>();
        using var stream = new MemoryStream(bytes, writable: false);
        while (stream.Position < stream.Length)
        {
            var (field, wire) = Tag(stream);
            switch (wire)
            {
                case 0:
                    fields.Add((field, Varint(stream)));
                    break;
                case 2:
                    fields.Add((field, Bytes(stream, Length(stream, stream.Length))));
                    break;
                default:
                    SkipScalar(stream, wire, stream.Length);
                    break;
            }
        }
        return fields;
    }

    private static byte[] Bytes(Stream stream, long length)
    {
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static (long Field, int Wire) Tag(Stream stream)
    {
        var tag = Varint(stream);
        var field = (long)(tag >> 3);
        if (field == 0)
            throw new InvalidDataException("field number 0");
        return (field, (int)(tag & 7));
    }

    private static long Length(Stream stream, long end)
    {
        var length = Varint(stream);
        if (length > (ulong)(end - stream.Position))
            throw new InvalidDataException("a field longer than its message");
        return (long)length;
    }

    private static void SkipScalar(Stream stream, int wire, long end)
    {
        var bytes = wire switch
        {
            0 => -1,
            1 => 8,
            5 => 4,
            _ => throw new InvalidDataException($"wire type {wire}"),     // groups (3, 4) are not in ONNX files
        };
        if (bytes < 0)
            Varint(stream);
        else if (end - stream.Position < bytes)
            throw new InvalidDataException("a field longer than its message");
        else
            stream.Seek(bytes, SeekOrigin.Current);
    }

    private static ulong Varint(Stream stream)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = stream.ReadByte();
            if (b < 0)
                throw new InvalidDataException("the file ends inside a number");
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return value;
        }
        throw new InvalidDataException("a number longer than 64 bits");
    }
}
