using System.IO.Compression;
using System.Text;
using FastFiles.Core.Archives;
using Xunit;

namespace FastFiles.Tests.Archives;

public sealed class ZipCompatibilityTests
{
    // zip -r: a folder, a text file, a non-ASCII name, an empty folder and an empty file
    private const string Recursive =
        "UEsDBAoAAAAAAK2rm10AAAAAAAAAAAAAAAAEABwAb2FrL1VUCQADNoMxazaDMWt1eAsAAQQAAAAABAAAAABQSwMEFAAAAAgAraubXWha6xEwAAAAsAAAAAwA"
        + "HABvYWsvbGVhZi50eHRVVAkAAzaDMWs2gzFrdXgLAAEEAAAAAAQAAAAAK8lIVSgszUzOVkgqyi/PU0jLr1DIKs0tKFbIL0stUigBSuckVlUqpOSnc5UMArUA"
        + "UEsDBAoAAAAAAK2rm13RXNvLBAAAAAQAAAALABwAb2FrL+advi50eHRVVAkAAzaDMWs2gzFrdXgLAAEEAAAAAAQAAAAAcGluZVBLAwQKAAAAAACtq5tdAAAA"
        + "AAAAAAAAAAAACgAcAG9hay9lbXB0eS9VVAkAAzaDMWs2gzFrdXgLAAEEAAAAAAQAAAAAUEsDBAoAAAAAAK2rm10AAAAAAAAAAAAAAAAMABwAb2FrL25vbmUu"
        + "YmluVVQJAAM2gzFrNoMxa3V4CwABBAAAAAAEAAAAAFBLAQIeAwoAAAAAAK2rm10AAAAAAAAAAAAAAAAEABgAAAAAAAAAEADtQQAAAABvYWsvVVQFAAM2gzFr"
        + "dXgLAAEEAAAAAAQAAAAAUEsBAh4DFAAAAAgAraubXWha6xEwAAAAsAAAAAwAGAAAAAAAAQAAAKSBPgAAAG9hay9sZWFmLnR4dFVUBQADNoMxa3V4CwABBAAA"
        + "AAAEAAAAAFBLAQIeAwoAAAAAAK2rm13RXNvLBAAAAAQAAAALABgAAAAAAAEAAACkgbQAAABvYWsv5p2+LnR4dFVUBQADNoMxa3V4CwABBAAAAAAEAAAAAFBL"
        + "AQIeAwoAAAAAAK2rm10AAAAAAAAAAAAAAAAKABgAAAAAAAAAEADtQf0AAABvYWsvZW1wdHkvVVQFAAM2gzFrdXgLAAEEAAAAAAQAAAAAUEsBAh4DCgAAAAAA"
        + "raubXQAAAAAAAAAAAAAAAAwAGAAAAAAAAAAAAKSBQQEAAG9hay9ub25lLmJpblVUBQADNoMxa3V4CwABBAAAAAAEAAAAAFBLBQYAAAAABQAFAI8BAACHAQAA"
        + "AAA=";

    // zip -q - pipe.txt | cat
    private const string PipedOutput =
        "UEsDBBQACAAIAK2rm10AAAAAAAAAAC4AAAAIABwAcGlwZS50eHRVVAkAAzaDMWs2gzFrdXgLAAEEAAAAAAQAAAAAKy/KLClJzVPIzCvJV0hUKMgsSNXByeEC"
        + "AFBLBwj1XSsbGQAAAC4AAABQSwECHgMUAAgACACtq5td9V0rGxkAAAAuAAAACAAYAAAAAAABAAAApIEAAAAAcGlwZS50eHRVVAUAAzaDMWt1eAsAAQQAAAAA"
        + "BAAAAABQSwUGAAAAAAEAAQBOAAAAawAAAAAA";

    // zip -q - - < file | cat
    private const string RedirectedInput =
        "UEsDBC0ACAAIAEmsm10AAAAA//////////8BABQALQEAEAAoAAAAAAAAAAAAAAAAAAAAKy5JzEtJLEpRyMwrKC1RSCvKz1VIVEjLzEnVAQqV5AM5BZkFqVwA"
        + "UEsHCLz5FLQnAAAAAAAAACgAAAAAAAAAUEsBAh4DLQAIAAgASaybXbz5FLQnAAAAKAAAAAEAAAAAAAAAAQAAAKSBAAAAAC1QSwUGAAAAAAEAAQAvAAAAcgAA"
        + "AAAA";

    // printf ... | zip -q - - | cat
    private const string PipedBoth =
        "UEsDBC0ACAAIALOrm10AAAAA//////////8BABQALQEAEAAAAAAAAAAAAAAAAAAAAAAASyvKz1UoLknMS0ksSlHIzCsoLQGSJfkKiQoFmQWpOnjkuABQSwcI"
        + "Dy4OZyMAAAAAAAAAPAAAAAAAAABQSwECHgMtAAgACACzq5tdDy4OZyMAAAA8AAAAAQAAAAAAAAABAAAAgBEAAAAALVBLBQYAAAAAAQABAC8AAABuAAAAAAA=";

    // Python zipfile, force_zip64, written to a stream that cannot seek
    private const string PythonForced =
        "UEsDBC0ACAAAAAU5plgAAAAA//////////8PABQAbWFwbGUvZm9yY2UudHh0AQAQAAAAAAAAAAAAAAAAAAAAAABmb3JjZWQgemlwNjQgZm9yY2VkIHppcDY0"
        + "IGZvcmNlZCB6aXA2NApQSwcIdVNyzicAAAAAAAAAJwAAAAAAAABQSwMELQAICAgABTmmWAAAAAD//////////w0AFABtYXBsZS/mpZMudHh0AQAQAAAAAAAA"
        + "AAAAAAAAAAAAAADLTSzISVXIRZBcAFBLBwg8Qw8aCwAAAAAAAAASAAAAAAAAAFBLAQItAy0ACAAAAAU5plh1U3LOJwAAACcAAAAPAAAAAAAAAAAAAACAAQAA"
        + "AABtYXBsZS9mb3JjZS50eHRQSwECLQMtAAgICAAFOaZYPEMPGgsAAAASAAAADQAAAAAAAAAAAAAAgAGAAAAAbWFwbGUv5qWTLnR4dFBLBQYAAAAAAgACAHgA"
        + "AADiAAAAAAA=";

    // zip -q g.zip - < file
    private const string StandardInput =
        "UEsDBC0AAAAIAEmsm128+RS0//////////8BABQALQEAEAAoAAAAAAAAACcAAAAAAAAAKy5JzEtJLEpRyMwrKC1RSCvKz1VIVEjLzEnVAQqV5AM5BZkFqVwA"
        + "UEsBAh4DLQAAAAgASaybXbz5FLQnAAAAKAAAAAEAAAAAAAAAAQAAAKSBAAAAAC1QSwYGLAAAAAAAAAAeAy0AAAAAAAAAAAABAAAAAAAAAAEAAAAAAAAALwAA"
        + "AAAAAABaAAAAAAAAAFBLBgcAAAAAiQAAAAAAAAABAAAAUEsFBgAAAAABAAEALwAAAFoAAAAAAA==";

    private static Dictionary<string, string> Read(byte[] bytes)
    {
        var reader = ZipBytes.Open(bytes);
        var names = ZipNames.For(reader.Entries, ZipNameCoding.Automatic, 437);
        var contents = ZipContents.Build(reader, names, default);
        Assert.Empty(contents.LeftOut);
        return reader.Entries.ToDictionary(e => names.Decode(e)!, e =>
        {
            var (fault, output) = ZipBytes.Extract(reader, e);
            Assert.Equal(ZipFault.None, fault);
            return Encoding.UTF8.GetString(output);
        });
    }

    private static string Lines(string line, int times) => string.Concat(Enumerable.Repeat(line + "\n", times));

    [Fact]
    public void InfoZipRecursive() => Assert.Equal(new()
    {
        ["oak/"] = "", ["oak/empty/"] = "", ["oak/none.bin"] = "", ["oak/松.txt"] = "pine",
        ["oak/leaf.txt"] = Lines("the quick brown fox jumps over the lazy dog", 4),
    }, Read(Convert.FromBase64String(Recursive)));

    [Theory]
    [InlineData(PipedOutput, "pipe.txt", "written into a pipe, into a pipe, into a pipe\n")]
    [InlineData(RedirectedInput, "-", "standard input from a file, into a pipe\n")]
    public void InfoZipIntoAPipe(string zip, string name, string content) =>
        Assert.Equal(new() { [name] = content }, Read(Convert.FromBase64String(zip)));

    [Fact]
    public void PythonWithForcedZip64() => Assert.Equal(new()
    {
        ["maple/force.txt"] = "forced zip64 forced zip64 forced zip64\n",
        ["maple/楓.txt"] = "maple maple maple\n",
    }, Read(Convert.FromBase64String(PythonForced)));

    // Info-ZIP takes the mode of its input for the entry: read from a pipe, it is marked as a FIFO, which is special.
    [Fact]
    public void InfoZipFromAPipeMarksTheEntryAsSpecial() =>
        Assert.Equal(ZipRefusal.Special, Assert.Single(ZipBytes.Open(Convert.FromBase64String(PipedBoth)).Entries).Refusal);

    // Written into a file, Info-ZIP adds a Zip64 end that no field of the end record asks for, with the same values.
    [Fact]
    public void InfoZipFromStandardInputIntoAFileHasASecondEnd() =>
        Assert.Equal(new() { ["-"] = "standard input from a file, into a pipe\n" }, Read(Convert.FromBase64String(StandardInput)));

    private sealed class Forward(Stream target) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => target.Write(buffer, offset, count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DotNetZipArchive(bool seekable)
    {
        var large = string.Concat(Enumerable.Range(0, 50_000).Select(i => $"row {i};"));
        var expected = new Dictionary<string, string> { ["空的.txt"] = "", ["資料夾/"] = "", ["資料夾/子/"] = "", ["資料夾/橡樹.txt"] = "橡樹", ["large.csv"] = large };
        var target = new MemoryStream();
        using (var archive = new ZipArchive(seekable ? target : new Forward(target), ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in expected)
            {
                var entry = archive.CreateEntry(name);
                if (name.EndsWith('/')) continue;
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        Assert.Equal(expected, Read(target.ToArray()));
    }
}
