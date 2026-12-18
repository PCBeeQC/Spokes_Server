using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Tests.Helpers;
using Xunit;

namespace Spokes_Server.Tests.Core.Data.Repositories.Communication;

public class ReportedMessageRepositoryTests : RepositoryTestFixture<ReportedMessageRepository>
{
    [Fact]
    public void GetFilePath_SavesInReportedMessagesDirectory()
    {
        var report = new ReportedMessage
        {
            Id = "rep-disk",
            MessageId = "msg-disk",
            ReporterId = "userB"
        };

        _repo.Save(report);
        _writer.FlushAll();

        var expectedPath = Path.Combine(_testDataDir, "Communication", "ReportedMessages", "rep-disk.json");
        Assert.True(File.Exists(expectedPath));
    }
}
