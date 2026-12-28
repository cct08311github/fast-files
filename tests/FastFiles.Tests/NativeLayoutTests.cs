using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

/// <summary>
/// The sizes and places Windows expects on 64 bits. A wrong one would read or write beside the field, so they are
/// checked wherever the tests run.
/// </summary>
public sealed class NativeLayoutTests
{
    [Fact]
    public void StructuresHaveTheSizesOfWindows()
    {
        Assert.Equal(16, Unsafe.SizeOf<Native.UnicodeString>());
        Assert.Equal(48, Unsafe.SizeOf<Native.ObjectAttributes>());
        Assert.Equal(16, Unsafe.SizeOf<Native.IoStatusBlock>());
        Assert.Equal(24, Unsafe.SizeOf<Native.RenameInformation>());
        Assert.Equal(24, Unsafe.SizeOf<Native.IdInfo>());
        Assert.Equal(40, Unsafe.SizeOf<Native.BasicInfo>());
        Assert.Equal(24, Unsafe.SizeOf<Native.StandardInfo>());
        Assert.Equal(8, Unsafe.SizeOf<Native.AttributeTagInfo>());
        Assert.Equal(32, Unsafe.SizeOf<Native.FullSizeInformation>());
    }

    [Fact]
    public void FieldsAreWhereWindowsLooks()
    {
        static int At<T>(string field) => (int)Marshal.OffsetOf<T>(field);
        Assert.Equal(2, At<Native.UnicodeString>(nameof(Native.UnicodeString.MaximumLength)));
        Assert.Equal(8, At<Native.UnicodeString>(nameof(Native.UnicodeString.Buffer)));
        Assert.Equal(8, At<Native.ObjectAttributes>(nameof(Native.ObjectAttributes.RootDirectory)));
        Assert.Equal(16, At<Native.ObjectAttributes>(nameof(Native.ObjectAttributes.ObjectName)));
        Assert.Equal(24, At<Native.ObjectAttributes>(nameof(Native.ObjectAttributes.Attributes)));
        Assert.Equal(32, At<Native.ObjectAttributes>(nameof(Native.ObjectAttributes.SecurityDescriptor)));
        Assert.Equal(40, At<Native.ObjectAttributes>(nameof(Native.ObjectAttributes.SecurityQualityOfService)));
        Assert.Equal(8, At<Native.IoStatusBlock>(nameof(Native.IoStatusBlock.Information)));
        Assert.Equal(4, At<Native.AttributeTagInfo>(nameof(Native.AttributeTagInfo.ReparseTag)));
        Assert.Equal(8, At<Native.RenameInformation>(nameof(Native.RenameInformation.RootDirectory)));
        Assert.Equal(16, At<Native.RenameInformation>(nameof(Native.RenameInformation.FileNameLength)));
        Assert.Equal(20, At<Native.RenameInformation>(nameof(Native.RenameInformation.FileName)));
        Assert.Equal(8, At<Native.IdInfo>(nameof(Native.IdInfo.FileIdLow)));
        Assert.Equal(32, At<Native.BasicInfo>(nameof(Native.BasicInfo.FileAttributes)));
        Assert.Equal(16, At<Native.StandardInfo>(nameof(Native.StandardInfo.NumberOfLinks)));
        Assert.Equal(21, At<Native.StandardInfo>(nameof(Native.StandardInfo.Directory)));
        Assert.Equal(8, At<Native.FullSizeInformation>(nameof(Native.FullSizeInformation.CallerAvailableAllocationUnits)));
        Assert.Equal(24, At<Native.FullSizeInformation>(nameof(Native.FullSizeInformation.SectorsPerAllocationUnit)));
        Assert.Equal(28, At<Native.FullSizeInformation>(nameof(Native.FullSizeInformation.BytesPerSector)));
    }

    [Theory]
    [InlineData(@"C:\a\b", @"\??\C:\a\b")]
    [InlineData("C:/a/b/", @"\??\C:\a\b")]
    [InlineData(@"C:\a.\b ", @"\??\C:\a.\b ")]
    [InlineData(@"C:\", @"\??\C:\")]
    [InlineData(@"\\server\share\x", @"\??\UNC\server\share\x")]
    [InlineData(@"\\?\UNC\server\share", @"\??\UNC\server\share")]
    [InlineData(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\", @"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\")]
    [InlineData(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\a\", @"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\a")]
    [InlineData(@"\\?\C:\", @"\??\C:\")]
    [InlineData(@"\\?\UNC\server\share\x}", @"\??\UNC\server\share\x}")]
    [InlineData(@"C:\a\{b}\", @"\??\C:\a\{b}")]
    [InlineData(@"\\server\share\DavWWWRoot", @"\??\UNC\server\share\DavWWWRoot")]
    [InlineData(@"\\?\Volume{1234}\", null)]
    [InlineData(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}", null)]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume1\x", null)]
    [InlineData(@"\\?\PhysicalDrive0", null)]
    [InlineData(@"\\?\pipe\x", null)]
    [InlineData(@"\\?\C:", null)]
    [InlineData(@"//?/GLOBALROOT/Device", null)]
    [InlineData("//?/C:/x/a.", null)]
    [InlineData("//?/C:/x", null)]
    [InlineData(@"\/?\C:\x", null)]
    [InlineData(@"\\?\UNC\server", null)]
    [InlineData(@"\\?\UNC\\share", null)]
    [InlineData(@"\\?\UNC\server@80\share", null)]
    [InlineData(@"\\?\UNC\server@SSL\share", null)]
    [InlineData(@"\\?\UNC\.\share", null)]
    [InlineData(@"\\?\UNC\?\share", null)]
    [InlineData(@"\\?\UNC\server\DavWWWRoot", null)]
    [InlineData(@"\\?\unc\server\davwwwroot\x", null)]
    [InlineData(@"\\server\DavWWWRoot", null)]
    [InlineData(@"\\server\DAVWWWROOT\x", null)]
    [InlineData(@"\\server\\DavWWWRoot\x", null)]
    [InlineData(@"\\server\DavWWWRoot.\x", null)]
    [InlineData(@"\\server@SSL\DavWWWRoot", null)]
    [InlineData(@"relative\path", null)]
    [InlineData(@"C:relative", null)]
    [InlineData(@"\\.\PhysicalDrive0", null)]
    [InlineData(@"\\server@80\share", null)]
    public void PathsForTheSystemKeepNamesAsTheyAre(string path, string? expected) => Assert.Equal(expected, SafeNames.NtPath(path));
}
