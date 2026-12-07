using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Storage;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Maintenance;

public class StorageMaintenanceServiceTests : TestDataTestBase
{
    private readonly ServiceProvider _serviceProvider;
    private readonly Database _db;
    private readonly StorageMaintenanceService _maintenanceService;
    private readonly string _uploadsDir;

    public StorageMaintenanceServiceTests()
    {
        var services = new ServiceCollection();

        var configDict = new Dictionary<string, string?> { ["DataPath"] = _testDataPath , ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"};
        var config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddSpokesDatabase();

        var mockFileService = new Mock<IFileService>();
        services.AddSingleton(mockFileService.Object);

        _serviceProvider = services.BuildServiceProvider();
        _db = _serviceProvider.GetRequiredService<Database>();

        _uploadsDir = Path.Combine(_testDataPath, "Uploads");
        Directory.CreateDirectory(_uploadsDir);

        _maintenanceService = new StorageMaintenanceService(
            _db,
            config,
            NullLogger<StorageMaintenanceService>.Instance);
    }

    public override void Dispose()
    {
        _serviceProvider.Dispose();
        base.Dispose();
    }

    [Fact]
    public async Task PurgeOrphanedUploadsAsync_WhenNoFiles_ReturnsZero()
    {
        var result = await _maintenanceService.PurgeOrphanedUploadsAsync(TimeSpan.Zero);

        Assert.Equal(0, result.FilesScanned);
        Assert.Equal(0, result.OrphansDeleted);
        Assert.Equal(0, result.BytesReclaimed);
    }

    [Fact]
    public async Task PurgeOrphanedUploadsAsync_WhenOrphanExistsPastSafetyWindow_DeletesOrphan()
    {
        var orphanFolder = Path.Combine(_uploadsDir, "notes", "n1");
        Directory.CreateDirectory(orphanFolder);
        var orphanFile = Path.Combine(orphanFolder, "orphan.png");
        File.WriteAllText(orphanFile, "abandoned content");
        File.SetLastWriteTimeUtc(orphanFile, DateTime.UtcNow.AddMinutes(-30));

        var result = await _maintenanceService.PurgeOrphanedUploadsAsync(TimeSpan.FromMinutes(15));

        Assert.Equal(1, result.FilesScanned);
        Assert.Equal(1, result.OrphansDeleted);
        Assert.True(result.BytesReclaimed > 0);
        Assert.False(File.Exists(orphanFile));
        Assert.False(Directory.Exists(orphanFolder)); // Folder pruned
    }

    [Fact]
    public async Task PurgeOrphanedUploadsAsync_WhenFileIsActiveReference_PreservesFile()
    {
        var albumFolder = Path.Combine(_uploadsDir, "albums", "alb-123");
        Directory.CreateDirectory(albumFolder);
        var activeFile = Path.Combine(albumFolder, "design.pdf");
        File.WriteAllText(activeFile, "active document content");
        File.SetLastWriteTimeUtc(activeFile, DateTime.UtcNow.AddHours(-1));

        // Register active reference in Database
        var album = new Spokes_Server.Core.Models.Communication.Album
        {
            Id = "alb-123",
            Media =
            [
                new Spokes_Server.Core.Models.Communication.AlbumMedia
                {
                    FileName = "design.pdf",
                    FilePath = "/spokesapi/files/albums/alb-123/design.pdf",
                    FileSizeBytes = 100
                }
            ]
        };
        _db.Albums.Save(album);

        var result = await _maintenanceService.PurgeOrphanedUploadsAsync(TimeSpan.FromMinutes(15));

        Assert.Equal(1, result.FilesScanned);
        Assert.Equal(0, result.OrphansDeleted);
        Assert.True(File.Exists(activeFile));
        Assert.True(Directory.Exists(albumFolder));
    }

    [Fact]
    public async Task PurgeOrphanedUploadsAsync_WhenFileIsWithinSafetyWindow_PreservesFile()
    {
        var noteFolder = Path.Combine(_uploadsDir, "albums", "in-flight");
        Directory.CreateDirectory(noteFolder);
        var inFlightFile = Path.Combine(noteFolder, "uploading.bin");
        File.WriteAllText(inFlightFile, "in-flight content");
        File.SetLastWriteTimeUtc(inFlightFile, DateTime.UtcNow.AddMinutes(-5)); // Modified 5 mins ago

        var result = await _maintenanceService.PurgeOrphanedUploadsAsync(TimeSpan.FromMinutes(15));

        Assert.Equal(1, result.FilesScanned);
        Assert.Equal(0, result.OrphansDeleted);
        Assert.True(File.Exists(inFlightFile));
    }

    [Fact]
    public async Task PurgeOrphanedUploadsAsync_WhenFileIsTemp_PreservesFile()
    {
        var tempFolder = Path.Combine(_uploadsDir, "temp");
        Directory.CreateDirectory(tempFolder);
        var tempFile = Path.Combine(tempFolder, "chunk1.tmp");
        File.WriteAllText(tempFile, "chunk data");
        File.SetLastWriteTimeUtc(tempFile, DateTime.UtcNow.AddHours(-2));

        var result = await _maintenanceService.PurgeOrphanedUploadsAsync(TimeSpan.FromMinutes(15));

        Assert.Equal(1, result.FilesScanned);
        Assert.Equal(0, result.OrphansDeleted);
        Assert.True(File.Exists(tempFile));
    }

    [Fact]
    public async Task PurgeOrphanedUploadsAsync_PreservesCompanionThumbnail_WhenParentIsActive()
    {
        var albumFolder = Path.Combine(_uploadsDir, "albums", "alb-thumb");
        Directory.CreateDirectory(albumFolder);
        var imgFile = Path.Combine(albumFolder, "photo.jpg");
        var thumbFile = Path.Combine(albumFolder, "photo_thumb.jpg");
        File.WriteAllText(imgFile, "photo image");
        File.WriteAllText(thumbFile, "thumbnail image");
        File.SetLastWriteTimeUtc(imgFile, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(thumbFile, DateTime.UtcNow.AddHours(-1));

        var album = new Spokes_Server.Core.Models.Communication.Album
        {
            Id = "alb-thumb",
            Media =
            [
                new Spokes_Server.Core.Models.Communication.AlbumMedia
                {
                    FileName = "photo.jpg",
                    FilePath = "/spokesapi/files/albums/alb-thumb/photo.jpg",
                    FileSizeBytes = 100
                }
            ]
        };
        _db.Albums.Save(album);

        var result = await _maintenanceService.PurgeOrphanedUploadsAsync(TimeSpan.FromMinutes(15));

        Assert.Equal(2, result.FilesScanned);
        Assert.Equal(0, result.OrphansDeleted);
        Assert.True(File.Exists(imgFile));
        Assert.True(File.Exists(thumbFile));
    }

    [Fact]
    public async Task PurgeOrphanedUploadsAsync_PreservesCanonicalCompanionThumbnail_WithOriginalExtension_WhenParentIsActive()
    {
        var chatFolder = Path.Combine(_uploadsDir, "chat", "chan-thumb");
        Directory.CreateDirectory(chatFolder);
        var imgFile = Path.Combine(chatFolder, "639258792452643189_33f81df7.jpg");
        var canonicalThumbFile = Path.Combine(chatFolder, "639258792452643189_33f81df7.jpg_thumb.jpg");
        File.WriteAllText(imgFile, "photo image");
        File.WriteAllText(canonicalThumbFile, "canonical thumbnail image");
        File.SetLastWriteTimeUtc(imgFile, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(canonicalThumbFile, DateTime.UtcNow.AddHours(-1));

        var msg = new Spokes_Server.Core.Models.Communication.ChatMessage
        {
            Id = "msg-chat-thumb",
            ChannelId = "chan-thumb",
            Attachments =
            [
                new Spokes_Server.Core.Models.Communication.ChatAttachment
                {
                    FileName = "photo.jpg",
                    FilePath = "/spokesapi/files/chat/chan-thumb/639258792452643189_33f81df7.jpg",
                    FileSizeBytes = 100
                }
            ]
        };
        _db.ChatMessages.Save(msg);

        var result = await _maintenanceService.PurgeOrphanedUploadsAsync(TimeSpan.FromMinutes(15));

        Assert.Equal(2, result.FilesScanned);
        Assert.Equal(0, result.OrphansDeleted);
        Assert.True(File.Exists(imgFile));
        Assert.True(File.Exists(canonicalThumbFile));
    }

    [Fact]
    public async Task PurgeOrphanedPdfsAsync_PreservesContributorActiveAndDeletesOrphans()
    {
        var pdfQuotesDir = Path.Combine(_testDataPath, "PDFs", "Quotes");
        Directory.CreateDirectory(pdfQuotesDir);
        var activePdf = Path.Combine(pdfQuotesDir, "q-active.pdf");
        var orphanPdf = Path.Combine(pdfQuotesDir, "q-orphan.pdf");
        File.WriteAllText(activePdf, "%PDF active");
        File.WriteAllText(orphanPdf, "%PDF orphan");
        File.SetLastWriteTimeUtc(activePdf, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(orphanPdf, DateTime.UtcNow.AddHours(-1));

        var mockContributor = new Mock<Spokes_Server.Core.Modules.IStorageMaintenanceContributor>();
        mockContributor.SetupGet(c => c.ModuleId).Returns("TestModule");
        mockContributor.Setup(c => c.CollectActivePdfRelativePaths(It.IsAny<HashSet<string>>()))
            .Callback<HashSet<string>>(set => set.Add(activePdf));

        var config = _serviceProvider.GetRequiredService<IConfiguration>();
        var serviceWithContributor = new StorageMaintenanceService(
            _db,
            config,
            NullLogger<StorageMaintenanceService>.Instance,
            [mockContributor.Object]);

        var result = await serviceWithContributor.PurgeOrphanedPdfsAsync(TimeSpan.FromMinutes(15));

        Assert.Equal(2, result.FilesScanned);
        Assert.Equal(1, result.OrphansDeleted);
        Assert.True(File.Exists(activePdf));
        Assert.False(File.Exists(orphanPdf));
    }

    [Fact]
    public async Task PurgeOrphanedUploadsAsync_PreservesModuleContributorReferencedPaths()
    {
        var docFolder = Path.Combine(_uploadsDir, "signatures", "emp-1");
        Directory.CreateDirectory(docFolder);
        var sigFile = Path.Combine(docFolder, "sig.png");
        File.WriteAllText(sigFile, "png bytes");
        File.SetLastWriteTimeUtc(sigFile, DateTime.UtcNow.AddHours(-1));

        var mockContributor = new Mock<Spokes_Server.Core.Modules.IStorageMaintenanceContributor>();
        mockContributor.SetupGet(c => c.ModuleId).Returns("TestModule");
        mockContributor.Setup(c => c.CollectReferencedFilePaths(It.IsAny<HashSet<string>>()))
            .Callback<HashSet<string>>(set => set.Add("/spokesapi/files/signatures/emp-1/sig.png"));

        var config = _serviceProvider.GetRequiredService<IConfiguration>();
        var serviceWithContributor = new StorageMaintenanceService(
            _db,
            config,
            NullLogger<StorageMaintenanceService>.Instance,
            [mockContributor.Object]);

        var result = await serviceWithContributor.PurgeOrphanedUploadsAsync(TimeSpan.FromMinutes(15));

        Assert.Equal(1, result.FilesScanned);
        Assert.Equal(0, result.OrphansDeleted);
        Assert.True(File.Exists(sigFile));
    }

    [Fact]
    public void PurgeStaleDeviceSessions_RemovesSystemRendererHeadlessExpiredAndOldExpiredSessions()
    {
        _db.DeviceSessions.Save(new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sr-legacy",
            EmployeeId = Spokes_Server.Core.Security.SpokesInternalAuthConstants.SystemRendererId,
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });
        _db.DeviceSessions.Save(new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "hl-expired",
            EmployeeId = "emp-1",
            DeviceName = Spokes_Server.Core.Security.SpokesInternalAuthConstants.HeadlessRendererName,
            ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
        });
        _db.DeviceSessions.Save(new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "hl-active",
            EmployeeId = "emp-1",
            DeviceName = Spokes_Server.Core.Security.SpokesInternalAuthConstants.HeadlessRendererName,
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });
        _db.DeviceSessions.Save(new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "user-old-revoked",
            EmployeeId = "emp-1",
            ExpiresAt = DateTime.UtcNow.AddDays(-60),
            RevokedAt = DateTime.UtcNow.AddDays(-45)
        });
        _db.DeviceSessions.Save(new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "user-active",
            EmployeeId = "emp-1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        });

        var removed = _maintenanceService.PurgeStaleDeviceSessions(TimeSpan.FromDays(30));

        Assert.Equal(3, removed);
        Assert.Null(_db.DeviceSessions.GetById("sr-legacy"));
        Assert.Null(_db.DeviceSessions.GetById("hl-expired"));
        Assert.NotNull(_db.DeviceSessions.GetById("hl-active"));
        Assert.Null(_db.DeviceSessions.GetById("user-old-revoked"));
        Assert.NotNull(_db.DeviceSessions.GetById("user-active"));
    }
}
