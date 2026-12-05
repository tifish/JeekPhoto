using System.Net;
using JeekTools.Sync;

namespace JeekPhoto.Tests;

public class JeekToolsSyncTests
{
    [Fact]
    public void StIgnoreMatcher_matches_syncthing_patterns_negation_and_includes()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(temp.FullName, ".stignore"), """
                // Comment line
                !important.tmp
                *.tmp
                (?i)secret_*.jpg
                (?d)cache/
                /rootonly.png
                #include extra-ignore.txt
                """);
            File.WriteAllText(Path.Combine(temp.FullName, "extra-ignore.txt"), """
                **/*.bak
                raw/[0-9]?.dng
                """);

            var matcher = StIgnoreMatcher.LoadFromDirectory(temp.FullName, defaultCaseInsensitive: true);

            // Built-in ignores
            Assert.True(matcher.IsIgnored(".stfolder"));
            Assert.True(matcher.IsIgnored(".stignore"));
            Assert.True(matcher.IsIgnored(".stversions/a.jpg"));
            Assert.True(matcher.IsIgnored("~syncthing~a.jpg.tmp"));
            Assert.True(matcher.IsIgnored(".syncthing.a.jpg.tmp"));
            Assert.True(matcher.IsIgnored(".trashed-123-IMG.jpg"));
            Assert.True(matcher.IsIgnored("Thumbs.db"));

            // Negation (first-match-wins)
            Assert.False(matcher.IsIgnored("important.tmp"));
            Assert.True(matcher.IsIgnored("other.tmp"));
            Assert.True(matcher.IsIgnored("sub/other.tmp"));

            // Case-insensitive and directory rules
            Assert.True(matcher.IsIgnored("SECRET_1.JPG"));
            Assert.True(matcher.IsIgnored("cache", isDirectory: true));
            Assert.True(matcher.IsIgnored("cache/thumb.jpg"));
            Assert.True(matcher.IsIgnored("a/cache/thumb.jpg"));

            // Root-anchored vs unanchored
            Assert.True(matcher.IsIgnored("rootonly.png"));
            Assert.False(matcher.IsIgnored("sub/rootonly.png"));

            // Included file rules
            Assert.True(matcher.IsIgnored("a/b/file.bak"));
            Assert.True(matcher.IsIgnored("file.bak"));
            Assert.True(matcher.IsIgnored("raw/1a.dng"));
            Assert.False(matcher.IsIgnored("raw/ab.dng"));
            Assert.False(matcher.IsIgnored("IMG_001.jpg"));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void StFolder_marker_circuit_breaker_halts_sync_when_marker_disappears()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var syncDir = Path.Combine(temp.FullName, "Folder");
            var indexDir = Path.Combine(temp.FullName, "Index");
            Directory.CreateDirectory(syncDir);
            File.WriteAllBytes(Path.Combine(syncDir, "A.jpg"), [1, 2, 3, 4]);

            var options = new SyncDirectoryOptions
            {
                RequireFolderMarker = true,
                AutoCreateFolderMarker = true,
                IndexStateDirectory = indexDir,
            };

            using (var engine = new FileSyncEngine(options))
            {
                var status = engine.GetDirectoryStatus(syncDir);
                Assert.True(status.DirectoryExists);
                Assert.True(status.MarkerValid);
                Assert.True(StFolderMarker.Exists(syncDir));
                Assert.True(Directory.Exists(StFolderMarker.GetPath(syncDir)));

                var manifest = engine.GetManifest(syncDir);
                Assert.Single(manifest.Files);

                // Simulate external drive unmounted -> empty directory without .stfolder!
                Directory.Delete(StFolderMarker.GetPath(syncDir), recursive: true);
                File.Delete(Path.Combine(syncDir, "A.jpg"));

                var brokenStatus = engine.GetDirectoryStatus(syncDir);
                Assert.True(brokenStatus.DirectoryExists);
                Assert.False(brokenStatus.MarkerValid);
                Assert.Throws<SyncFolderMarkerMissingException>(() => engine.GetManifest(syncDir));
            }

            // Even after restarting engine, persisted state remembers markerInitialized=true so it stays tripped!
            using (var restarted = new FileSyncEngine(options))
            {
                var status = restarted.GetDirectoryStatus(syncDir);
                Assert.False(status.MarkerValid);
                Assert.Throws<SyncFolderMarkerMissingException>(() => restarted.GetManifest(syncDir));

                // Re-mounting drive restores .stfolder (file or directory form) -> sync resumes.
                File.WriteAllText(StFolderMarker.GetPath(syncDir), "");
                File.WriteAllBytes(Path.Combine(syncDir, "A.jpg"), [1, 2, 3, 4]);
                var recovered = restarted.GetDirectoryStatus(syncDir);
                Assert.True(recovered.MarkerValid);
                Assert.Single(restarted.GetManifest(syncDir).Files);
            }
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void Persistent_index_preserves_revision_and_produces_delta_across_restart()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var syncDir = Path.Combine(temp.FullName, "Music");
            var indexDir = Path.Combine(temp.FullName, "Index");
            Directory.CreateDirectory(Path.Combine(syncDir, "ArtistA"));
            File.WriteAllBytes(Path.Combine(syncDir, "ArtistA", "01.flac"), [1, 2, 3, 4, 5]);
            File.WriteAllBytes(Path.Combine(syncDir, "ArtistA", "02.flac"), [6, 7, 8, 9, 10]);

            var options = new SyncDirectoryOptions
            {
                IncludeSubdirectories = true,
                IndexStateDirectory = indexDir,
            };

            long revBeforeRestart;
            using (var engine = new FileSyncEngine(options))
            {
                var m = engine.GetManifest(syncDir);
                Assert.Equal(2, m.Files.Count);
                revBeforeRestart = m.Revision;
                Assert.True(revBeforeRestart >= 1);
            }

            // Restart with zero disk changes -> exact same revision, Unchanged = true!
            using (var engine2 = new FileSyncEngine(options))
            {
                var unchanged = engine2.GetManifest(syncDir, sinceRevision: revBeforeRestart);
                Assert.True(unchanged.Unchanged);
                Assert.Equal(revBeforeRestart, unchanged.Revision);
                Assert.Empty(unchanged.Files);
            }

            // Modify disk while engine is offline: add 03.flac, delete 01.flac.
            File.Delete(Path.Combine(syncDir, "ArtistA", "01.flac"));
            File.WriteAllBytes(Path.Combine(syncDir, "ArtistA", "03.flac"), [11, 12, 13, 14]);

            // Restart -> produces incremental delta from revBeforeRestart without full manifest!
            using (var engine3 = new FileSyncEngine(options))
            {
                var delta = engine3.GetManifest(syncDir, sinceRevision: revBeforeRestart);
                Assert.False(delta.Unchanged);
                Assert.True(delta.IsDelta);
                Assert.Equal(revBeforeRestart + 1, delta.Revision);
                var added = Assert.Single(delta.Files);
                Assert.Equal("ArtistA/03.flac", added.RelativePath);
                var deleted = Assert.Single(delta.DeletedPaths);
                Assert.Equal("ArtistA/01.flac", deleted);
            }
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task Resumable_chunked_upload_resumes_from_offset_and_commits_atomically()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var syncDir = Path.Combine(temp.FullName, "Camera");
            Directory.CreateDirectory(syncDir);
            using var engine = new FileSyncEngine(new SyncDirectoryOptions
            {
                IncludeSubdirectories = false,
                IndexStateDirectory = Path.Combine(temp.FullName, "Index"),
            });

            var payload = new byte[200_000];
            Random.Shared.NextBytes(payload);
            var mtimeMs = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

            // Initially offset is 0.
            var status0 = engine.GetUploadOffset(syncDir, "dev1", "VID_BIG.mp4", payload.Length, mtimeMs);
            Assert.False(status0.Exists);
            Assert.Equal(0, status0.ReceivedBytes);

            // Upload first 80,000 bytes.
            var c1 = await engine.AppendUploadChunkAsync(
                syncDir, "dev1", "VID_BIG.mp4", offset: 0, totalSize: payload.Length, mtimeMs, overwrite: false,
                new MemoryStream(payload, 0, 80_000), CancellationToken.None);
            Assert.False(c1.Completed);
            Assert.Null(c1.Committed);
            Assert.Equal(80_000, c1.ReceivedBytes);
            Assert.False(File.Exists(Path.Combine(syncDir, "VID_BIG.mp4")));

            // Query offset after simulated disconnect.
            var status1 = engine.GetUploadOffset(syncDir, "dev1", "VID_BIG.mp4", payload.Length, mtimeMs);
            Assert.True(status1.Exists);
            Assert.Equal(80_000, status1.ReceivedBytes);

            // Upload remaining bytes -> commits!
            var c2 = await engine.AppendUploadChunkAsync(
                syncDir, "dev1", "VID_BIG.mp4", offset: 80_000, totalSize: payload.Length, mtimeMs, overwrite: false,
                new MemoryStream(payload, 80_000, payload.Length - 80_000), CancellationToken.None);
            Assert.True(c2.Completed);
            Assert.NotNull(c2.Committed);
            Assert.Equal("VID_BIG.mp4", c2.Committed!.RelativePath);
            Assert.Equal(payload.Length, c2.Committed.Size);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(syncDir, "VID_BIG.mp4")));

            // Offset resets after commit.
            var statusDone = engine.GetUploadOffset(syncDir, "dev1", "VID_BIG.mp4", payload.Length, mtimeMs);
            Assert.False(statusDone.Exists);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task Fingerprint_verified_rename_and_trashcan_delete_work()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var syncDir = Path.Combine(temp.FullName, "Library");
            Directory.CreateDirectory(syncDir);
            using var engine = new FileSyncEngine(new SyncDirectoryOptions
            {
                IncludeSubdirectories = true,
                DeleteMode = SyncDeleteMode.Trashcan,
                TrashRetention = TimeSpan.FromDays(30),
                IndexStateDirectory = Path.Combine(temp.FullName, "Index"),
            });

            var large = new byte[200_000];
            for (var i = 0; i < large.Length; i++) large[i] = (byte)(i % 251);
            var mtimeMs = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

            var uploaded = await engine.SaveUploadAsync(syncDir, "old.mp4", new MemoryStream(large), mtimeMs, false, "dev1", CancellationToken.None);
            var fp = engine.GetFingerprint(syncDir, "old.mp4");
            Assert.NotNull(fp);
            Assert.StartsWith($"{large.Length}:", fp!);

            // Wrong fingerprint is rejected safely.
            var wrong = await engine.RenameFileAsync(syncDir, "old.mp4", "new.mp4", uploaded.Size, uploaded.LastModifiedMs, $"{large.Length}:00000000000000000000000000000000", "dev1", CancellationToken.None);
            Assert.False(wrong.Renamed);
            Assert.True(wrong.SkippedMismatch);

            // Matching fingerprint renames in place.
            var renamed = await engine.RenameFileAsync(syncDir, "old.mp4", "sub/new.mp4", uploaded.Size, uploaded.LastModifiedMs, fp, "dev1", CancellationToken.None);
            Assert.True(renamed.Renamed);
            Assert.False(File.Exists(Path.Combine(syncDir, "old.mp4")));
            Assert.True(File.Exists(Path.Combine(syncDir, "sub", "new.mp4")));

            // Trashcan delete moves into .stversions instead of permanent deletion.
            var del = await engine.DeleteFileAsync(syncDir, "sub/new.mp4", renamed.Size, renamed.LastModifiedMs, "dev1", CancellationToken.None);
            Assert.True(del.Deleted);
            Assert.False(File.Exists(Path.Combine(syncDir, "sub", "new.mp4")));
            Assert.True(File.Exists(Path.Combine(syncDir, ".stversions", "sub", "new.mp4")));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void SyncPlanner_supports_directions_and_rename_folding()
    {
        var t = 1_700_000_000_000L;
        var baseMap = new Dictionary<string, SyncBaselineRecord>
        {
            ["a.jpg"] = new("a.jpg", 100, t, t),
            ["b.jpg"] = new("b.jpg", 200, t, t),
        };

        // SendOnly: phone deleted a.jpg -> prune baseline only (never DeleteRemote); phone added c.jpg -> Upload; PC added d.jpg -> ignore.
        var sendOnly = SyncPlanner.Plan(
            localFiles: [new("b.jpg", 200, t), new("c.jpg", 300, t)],
            remoteFiles: [new("a.jpg", 100, t), new("b.jpg", 200, t), new("d.jpg", 400, t)],
            baseline: baseMap,
            direction: SyncDirection.SendOnly);
        Assert.DoesNotContain(sendOnly, a => a is SyncPlanAction.DeleteRemote or SyncPlanAction.Download);
        Assert.Contains(sendOnly, a => a is SyncPlanAction.Upload { RelativePath: "c.jpg" });
        Assert.Contains(sendOnly, a => a is SyncPlanAction.PruneBaseline { RelativePath: "a.jpg" });

        // ReceiveOnly: PC deleted b.jpg -> DeleteLocal; PC added d.jpg -> Download; phone added c.jpg -> ignore.
        var recvOnly = SyncPlanner.Plan(
            localFiles: [new("a.jpg", 100, t), new("b.jpg", 200, t), new("c.jpg", 300, t)],
            remoteFiles: [new("a.jpg", 100, t), new("d.jpg", 400, t)],
            baseline: baseMap,
            direction: SyncDirection.ReceiveOnly);
        Assert.DoesNotContain(recvOnly, a => a is SyncPlanAction.Upload or SyncPlanAction.DeleteRemote);
        Assert.Contains(recvOnly, a => a is SyncPlanAction.DeleteLocal { RelativePath: "b.jpg" });
        Assert.Contains(recvOnly, a => a is SyncPlanAction.Download { RelativePath: "d.jpg" });

        // Rename folding: DeleteRemote(a.jpg, fp=X) + Upload(a_renamed.jpg, fp=X) -> RenameRemote.
        var folded = SyncPlanner.Plan(
            localFiles: [new("a_renamed.jpg", 100, t, "100:abcdef"), new("b.jpg", 200, t)],
            remoteFiles: [new("a.jpg", 100, t, "100:abcdef"), new("b.jpg", 200, t)],
            baseline: baseMap,
            direction: SyncDirection.SendReceive);
        var rename = Assert.Single(folded);
        var rr = Assert.IsType<SyncPlanAction.RenameRemote>(rename);
        Assert.Equal("a.jpg", rr.FromRemote.RelativePath);
        Assert.Equal("a_renamed.jpg", rr.ToLocal.RelativePath);
    }

    [Fact]
    public async Task LanDiscoveryBeacon_answers_matching_fingerprint_and_ignores_mismatch()
    {
        const int testPort = 47921;
        const string fp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        using var beacon = new LanDiscoveryBeacon(
            service: "jeekphoto-test",
            certificateFingerprint: fp,
            getAdvertisement: () => ("TestPC", 8443, ["192.168.1.50:8443"]),
            discoveryPort: testPort);
        beacon.Start();
        Assert.True(beacon.IsListening);

        var wrong = await LanDiscoveryBeacon.ProbeAsync(
            service: "jeekphoto-test",
            fingerprintPrefix: "ffffffffffffffff",
            timeout: TimeSpan.FromMilliseconds(250),
            discoveryPort: testPort,
            targetAddress: IPAddress.Loopback);
        Assert.Null(wrong);

        var matched = await LanDiscoveryBeacon.ProbeAsync(
            service: "jeekphoto-test",
            fingerprintPrefix: fp[..16],
            timeout: TimeSpan.FromMilliseconds(1500),
            discoveryPort: testPort,
            targetAddress: IPAddress.Loopback);
        Assert.NotNull(matched);
        Assert.Equal("TestPC", matched!.Name);
        Assert.Equal(8443, matched.Port);
        Assert.Contains("192.168.1.50:8443", matched.Hosts);
    }
}
