using System.Runtime.CompilerServices;
using System.Text;
using BDInfo;
using BDInfoLib;
using BDInfoLib.BDROM;
using BDInfoLib.BDROM.IO;

namespace BDInfo.Tests.Helpers;

[CollectionDefinition("BDInfoSettings", DisableParallelization = true)]
public sealed class BDInfoSettingsCollectionDefinition;

internal static class TestModuleInitializer
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        BDInfoLibSettings.ResetToDefault();
        BDInfoSettings.ResetToDefault();
    }
}

internal sealed class MemoryFileInfo : IFileInfo
{
    private readonly byte[] _data;

    public MemoryFileInfo(string name, byte[] data)
    {
        Name = name;
        FullName = $"memory:///{name}";
        Extension = Path.GetExtension(name);
        _data = data;
    }

    public string Name { get; }
    public string FullName { get; }
    public string Extension { get; }
    public long Length => _data.LongLength;
    public bool IsDir => false;
    public bool IsImage => false;

    public Stream OpenRead() => new MemoryStream(_data, writable: false);

    public StreamReader OpenText() => new(OpenRead(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
}

internal static class TestBufferHelper
{
    public static TSStreamBuffer CreateReadBuffer(ReadOnlySpan<byte> payload)
    {
        var buffer = new TSStreamBuffer();
        var bytes = payload.ToArray();
        buffer.Add(bytes, 0, bytes.Length);
        buffer.BeginRead();
        return buffer;
    }
}
