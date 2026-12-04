using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Constantine.Core;
using Xunit;

namespace Constantine.Tests;

public sealed class AtomicFileExporterTests
{
    [Fact]
    public async Task WriteSnapshotAsyncWritesIndentedJsonAtomicallyWithoutTempFiles()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"ff14bs-test-{Guid.NewGuid():N}");
        string targetFile = Path.Combine(tempDirectory, "progression.json");

        try
        {
            CharacterSyncSnapshot snapshot = new()
            {
                SchemaVersion = CharacterSyncSnapshot.CurrentSchemaVersion,
                ExportedAt = DateTimeOffset.UtcNow,
                GameVersion = "2026.11.10",
                CharacterHash = CharacterIdentity.ComputeContentIdHash(7UL),
                CharacterName = "Warrior OfLight",
                HomeWorld = "Gilgamesh",
                Categories = new Dictionary<string, CategoryProgressPayload>(StringComparer.Ordinal)
                {
                    [ProgressionCategories.Duties] = new CategoryProgressPayload
                    {
                        Unlocked = [4u],
                        Completed = [4u],
                    },
                },
            };

            await AtomicFileExporter.WriteSnapshotAsync(targetFile, snapshot, CancellationToken.None);

            Assert.True(File.Exists(targetFile));
            string[] tempFiles = Directory.GetFiles(tempDirectory, "*.tmp");
            Assert.Empty(tempFiles);

            byte[] rawBytes = await File.ReadAllBytesAsync(targetFile);
            Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);

            string content = await File.ReadAllTextAsync(targetFile);
            Assert.Contains("\n", content, StringComparison.Ordinal);

            CharacterSyncSnapshot? parsed = CharacterSyncJsonSerializer.DeserializeSnapshot(content);
            Assert.NotNull(parsed);
            Assert.Equal(2, parsed.SchemaVersion);
            Assert.True(parsed.Categories.TryGetValue(ProgressionCategories.Duties, out CategoryProgressPayload? duties));
            Assert.NotNull(duties.Unlocked);
            Assert.Equal([4u], duties.Unlocked);
            Assert.NotNull(duties.Completed);
            Assert.Equal([4u], duties.Completed);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }
}
