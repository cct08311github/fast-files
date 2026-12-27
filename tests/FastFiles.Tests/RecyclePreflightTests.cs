using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class RecyclePreflightTests
{
    private const string Folder = @"D:\山林", Name = "leaf🌱.txt";
    private const long Created = 638_700_000_000_000_000, Written = 638_800_000_000_000_000;
    private const ulong Volume = 0x1234_5678_90AB_CDEF;
    private static readonly FileEntry Row = new(Name, 43, Written, FileAttributes.Archive) { Created = Created };
    private static readonly ItemStamp Parent = new(new(Volume, 11), 0, Written, Written + 1,
        FileAttributes.Directory, 0, 1) { Created = Created };
    private static readonly ItemStamp File = new(new(Volume, ((UInt128)1 << 127) + 12), Row.Size, Written,
        Written + 1, Row.Attributes, 0, 1) { Created = Created };
    private static readonly RecycleObservation Seen = new(Folder, Folder + "\\" + Name, Parent, File,
        @"\Device\HarddiskVolume4", DriveType.Fixed, "NTFS", NoRecycleFiles: false, Elevated: false,
        new Guid("2ddecfe7-1a1c-419f-8c17-01a7e8818dff"));

    private static Listing List(FileEntry row, string folder = Folder) => Listing.Create([row], default, true, folder: folder);

    private static RecycleInput? Check(RecycleObservation? seen) => RecycleInput.Preflight(List(Row), [0], seen);

    [Fact]
    public void A_packet_can_be_compared_with_the_local_observations_but_cannot_replace_them()
    {
        var planned = Check(Seen);
        Assert.NotNull(planned);
        var bytes = planned.Encode();
        var received = RecycleInput.Read(new MemoryStream(bytes));
        Assert.NotNull(received);
        Assert.Equal(Folder, received.Folder);
        Assert.Equal(Name, received.Name);
        Assert.Equal(Volume, received.Volume);
        Assert.Equal(Seen.VolumeId, received.VolumeId);
        Assert.Equal(Parent.Id.File, received.FolderId);
        Assert.Equal(File.Id.File, received.FileId);
        Assert.Equal(File.Size, received.Size);
        Assert.Equal(Written, received.Modified);
        Assert.Equal(Created, received.Created);
        Assert.Equal(File.Changed, received.Changed);
        Assert.Equal(File.Attributes, received.Attributes);
        Assert.Equal(bytes, received.Encode());
        Assert.True(planned.Matches(received, List(Row), [0], Seen with { }));
        Assert.False(received.Matches(received, List(Row), [0], Seen));
        Assert.False(planned.Matches(null, List(Row), [0], Seen));
        Assert.False(planned.Matches(received, List(Row), [0], null));
        Assert.False(planned.Matches(received, List(Row).AsEarlier(), [0], Seen));
        Assert.False(planned.Matches(received, List(Row), [], Seen));
        Assert.False(planned.Matches(received, List(Row), [0], Seen with { NoRecycleFiles = true }));
    }

    [Fact]
    public void A_second_valid_candidate_is_not_the_original_even_with_the_same_file_name_and_size()
    {
        var plan = Check(Seen)!;
        var packet = RecycleInput.Read(new MemoryStream(plan.Encode()));
        RecycleObservation[] others =
        [
            Seen with { Folder = Parent with { Id = new(Volume, 21) } },
            Seen with { File = File with { Id = new(Volume, 12) } },
            Seen with { File = File with { Changed = File.Changed + 1 } },
        ];
        foreach (var other in others)
        {
            var valid = Check(other);
            Assert.NotNull(valid);
            var forged = RecycleInput.Read(new MemoryStream(valid.Encode()));
            Assert.NotNull(forged);
            Assert.False(plan.Matches(forged, List(Row), [0], Seen));
            Assert.False(plan.Matches(packet, List(Row), [0], other));
            Assert.False(plan.Matches(forged, List(Row), [0], other));
        }
    }

    [Fact]
    public void A_different_volume_GUID_alone_rejects_the_packet_and_the_reinspection()
    {
        Assert.Null(Check(Seen with { VolumeId = Guid.Empty }));
        var plan = Check(Seen)!;
        var other = Seen with { VolumeId = new Guid("3625c8f7-cc19-420f-87ba-5ebe9f7e8453") };
        var first = RecycleInput.Read(new MemoryStream(plan.Encode()));
        var second = RecycleInput.Read(new MemoryStream(Check(other)!.Encode()));
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.False(plan.Matches(first, List(Row), [0], other));
        Assert.False(plan.Matches(second, List(Row), [0], Seen));
        Assert.False(plan.Matches(second, List(Row), [0], other));
    }

    [Fact]
    public void Recheck_includes_the_local_device_and_server_flags_even_when_numerical_IDs_match()
    {
        var plan = Check(Seen)!;
        var packet = RecycleInput.Read(new MemoryStream(plan.Encode()));
        RecycleObservation[] others =
        [
            Seen with { Device = @"\Device\HarddiskVolume5" },
            Seen with { Folder = Parent with { Created = Created + 1 } },
            Seen with { Folder = Parent with { Id = Parent.Id with { OnServer = true } } },
            Seen with { File = File with { Id = File.Id with { OnServer = true } } },
        ];
        foreach (var other in others) Assert.False(plan.Matches(packet, List(Row), [0], other));
    }

    [Fact]
    public void Only_one_row_from_a_complete_listing_in_its_own_folder()
    {
        var pair = Listing.Create([Row, Row with { Name = "other.txt" }], new(SortColumn.Unsorted, false), true, folder: Folder);
        Assert.NotNull(RecycleInput.Preflight(pair, [0], Seen));
        Assert.Null(RecycleInput.Preflight(null, [0], Seen));
        Assert.Null(RecycleInput.Preflight(pair.AsEarlier(), [0], Seen));
        Assert.Null(RecycleInput.Preflight(Listing.Create([Row], default, true, "busy", Folder), [0], Seen));
        Assert.Null(RecycleInput.Preflight(Listing.Create([Row], default, true), [0], Seen));
        Assert.Null(RecycleInput.Preflight(List(Row, @"D:\草地"), [0], Seen));
        foreach (var indexes in (int[][])[[], [-1], [1], [2], [0, 0], [0, 1]])
            Assert.Null(RecycleInput.Preflight(pair, indexes, Seen));
        foreach (var name in new[] { Name, "LEAF🌱.txt" })
        {
            var twins = Listing.Create([Row, Row with { Name = name }], default, true, folder: Folder);
            Assert.Null(RecycleInput.Preflight(twins, [0], Seen));
        }
    }

    [Fact]
    public void The_file_must_agree_with_every_field_of_the_listing()
    {
        FileEntry[] rows =
        [
            Row with { Name = "LEAF🌱.txt" }, Row with { Size = Row.Size + 1 },
            Row with { Modified = Written + 1 }, Row with { Created = Created + 1 },
            Row with { Attributes = FileAttributes.Normal },
        ];
        foreach (var row in rows) Assert.Null(RecycleInput.Preflight(List(row), [0], Seen));
    }

    [Fact]
    public void Only_an_explicit_local_fixed_NTFS_result_with_policy_and_elevation_known()
    {
        Assert.Null(Check(null));
        foreach (var drive in Enum.GetValues<DriveType>().Append((DriveType)123).Where(d => d != DriveType.Fixed))
            Assert.Null(Check(Seen with { Drive = drive }));
        foreach (var system in new[] { "", "exFAT", "ReFS", "NTFS ", "NTFS\0" })
            Assert.Null(Check(Seen with { FileSystem = system }));
        foreach (var device in new[] { "", @"\??\D:\山林", @"\Device\Mup\trees", @"\Device\HarddiskVolume4\other" })
            Assert.Null(Check(Seen with { Device = device }));
        foreach (var refused in (bool?[])[null, true])
        {
            Assert.Null(Check(Seen with { NoRecycleFiles = refused }));
            Assert.Null(Check(Seen with { Elevated = refused }));
        }
    }

    [Fact]
    public void Both_handle_paths_must_match_exactly()
    {
        Assert.Null(Check(Seen with { FolderPath = @"D:\山林\sub" }));
        Assert.Null(Check(Seen with { FolderPath = @"d:\山林" }));
        Assert.Null(Check(Seen with { FilePath = @"D:\山林\sub\" + Name }));
        Assert.Null(Check(Seen with { FilePath = @"D:\山林\LEAF~1.TXT" }));
        Assert.Null(Check(Seen with { FilePath = @"D:\山林\LEAF🌱.txt" }));
        Assert.Null(Check(Seen with { FilePath = @"E:\山林\" + Name }));
    }

    [Fact]
    public void No_unknown_remote_duplicate_or_cross_volume_identity()
    {
        FileIdentity[] ids = [default, new(Volume, 0), new(Volume, UInt128.MaxValue), new(0, 19), new(17, 19)];
        foreach (var id in ids)
        {
            Assert.Null(Check(Seen with { Folder = Parent with { Id = id } }));
            Assert.Null(Check(Seen with { File = File with { Id = id } }));
        }
        Assert.Null(Check(Seen with { File = File with { Id = Parent.Id } }));
        Assert.Null(Check(Seen with { Folder = Parent with { Id = Parent.Id with { OnServer = true } } }));
        Assert.Null(Check(Seen with { File = File with { Id = File.Id with { OnServer = true } } }));
    }

    [Fact]
    public void Tags_links_and_unknown_times_are_refused_on_either_handle()
    {
        foreach (var stamp in new[] { Parent, File })
        {
            ItemStamp[] bad =
            [
                stamp with { ReparseTag = 0xA000_000C }, stamp with { ReparseTag = 0x9000_001A },
                stamp with { ReparseTag = 1 }, stamp with { Links = 0 }, stamp with { Links = 2 },
                stamp with { Created = 0 }, stamp with { Modified = ItemStamp.Ticks(0) },
                stamp with { Changed = DateTime.MaxValue.Ticks + 1 }, stamp with { Size = -1 },
            ];
            foreach (var value in bad)
                Assert.Null(Check(stamp == Parent ? Seen with { Folder = value } : Seen with { File = value }));
        }
        Assert.Null(Check(Seen with { Folder = Parent with { Attributes = FileAttributes.Archive } }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(0x10)]
    [InlineData(0x40)]
    [InlineData(0xA0)]
    [InlineData(0x400)]
    [InlineData(0x1000)]
    [InlineData(0x4000)]
    [InlineData(0x40000)]
    [InlineData(0x400000)]
    [InlineData(0x40000000)]
    public void Matching_attributes_do_not_make_a_protected_or_unknown_file_safe(int flags)
    {
        var attributes = (FileAttributes)flags;
        var seen = Seen with { File = File with { Attributes = attributes } };
        Assert.Null(RecycleInput.Preflight(List(Row with { Attributes = attributes }), [0], seen));
        if (attributes is not (0 or FileAttributes.Directory))
            Assert.Null(Check(Seen with { Folder = Parent with { Attributes = FileAttributes.Directory | attributes } }));
    }

    [Fact]
    public void A_zero_length_file_and_a_root_folder_use_the_exact_spelling()
    {
        var seen = Seen with { FolderPath = @"D:\", FilePath = @"D:\" + Name, File = File with { Size = 0 } };
        var row = Row with { Size = 0 };
        var candidate = RecycleInput.Preflight(List(row, @"D:\"), [0], seen);
        Assert.NotNull(candidate);
        Assert.Equal(0, candidate.Size);
        Assert.Null(RecycleInput.Preflight(List(row, @"D:\"), [0], seen with { FilePath = @"D:\\" + Name }));
    }

    [Fact]
    public void The_sender_refuses_broken_UTF16_in_either_field()
    {
        foreach (var invalid in new[] { "\uD800", "\uDC00", "\uDFFF\uD800" })
        {
            var bad = Row with { Name = Name + invalid };
            Assert.Null(RecycleInput.Preflight(List(bad), [0], Seen with { FilePath = Seen.FilePath + invalid }));
            var seen = Seen with { FolderPath = Folder + invalid, FilePath = Folder + invalid + "\\" + Name };
            Assert.Null(RecycleInput.Preflight(List(Row, seen.FolderPath), [0], seen));
        }
    }
}
