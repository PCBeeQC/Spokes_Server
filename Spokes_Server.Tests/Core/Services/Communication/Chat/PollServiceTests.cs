using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Tests.Core.Services.Communication.Chat;

public class PollServiceTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly IConfiguration _config;
    private readonly DiskPersistenceService _persistence;
    private readonly ChatPollRepository _polls;
    private readonly ChatChannelRepository _channels;
    private readonly EmployeeRepository _employees;
    private readonly TeamRepository _teams;
    private readonly ChatStateService _chatState;
    private readonly CryptoService _crypto;
    private readonly PollService _service;

    public PollServiceTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), "Spokes_Test_Polls_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDataDir);

        var configDict = new Dictionary<string, string?> { { "DataPath", _testDataDir }, { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" } };
        _config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();
        _persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);

        _polls = new ChatPollRepository(_persistence, _config);
        _channels = new ChatChannelRepository(_persistence, _config);
        _employees = new EmployeeRepository(_persistence, _config);
        _teams = new TeamRepository(_persistence, _config);

        _chatState = new ChatStateService();
        _crypto = new CryptoService();

        var commContext = new Mock<CommunicationContext>();
        commContext.Setup(c => c.ChatPolls).Returns(_polls);
        commContext.Setup(c => c.ChatChannels).Returns(_channels);

        var hrContext = new Mock<HrContext>();
        hrContext.Setup(h => h.Employees).Returns(_employees);
        hrContext.Setup(h => h.Teams).Returns(_teams);

        _service = new PollService(
            commContext.Object,
            hrContext.Object,
            chatState: _chatState,
            crypto: _crypto);
    }

    private (ChatChannel Channel, Employee Creator, Employee Voter1, Employee Voter2) SeedBasicChannelAndUsers(bool isEncrypted = false)
    {
        var creator = new Employee { Id = "emp-creator", FirstName = "Alice", LastName = "Smith", IsAdmin = false, Permissions = [AppPermissions.Chat.Use] };
        var voter1 = new Employee { Id = "emp-voter1", FirstName = "Bob", LastName = "Jones", IsAdmin = false, Permissions = [AppPermissions.Chat.Use] };
        var voter2 = new Employee { Id = "emp-voter2", FirstName = "Charlie", LastName = "Brown", IsAdmin = false, Permissions = [AppPermissions.Chat.Use] };
        _employees.Save(creator);
        _employees.Save(voter1);
        _employees.Save(voter2);

        var channel = new ChatChannel
        {
            Id = "chan-1",
            Name = "general",
            ChannelType = ChatChannelType.General,
            IsEncrypted = isEncrypted,
            EncryptedChannelKeys = isEncrypted
                ? new Dictionary<string, string>
                {
                    [creator.Id] = "wrapped-key-creator",
                    [voter1.Id] = "wrapped-key-voter1",
                    [voter2.Id] = "wrapped-key-voter2"
                }
                : new Dictionary<string, string>()
        };
        _channels.Save(channel);

        return (channel, creator, voter1, voter2);
    }

    [Fact]
    public void CreatePoll_WithValidInput_PersistsPollAndNotifiesChannel()
    {
        var (channel, creator, _, _) = SeedBasicChannelAndUsers();

        var result = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Where should we go for dinner?",
                Options =
                [
                    new() { Text = "Sushi", Emoji = "🍣" },
                    new() { Text = "Pizza", Emoji = "🍕" }
                ],
                AllowMultipleAnswers = false,
                AllowAddOptions = true,
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            },
            creator.Id);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value);
        Assert.Equal("Where should we go for dinner?", result.Value!.Question);
        Assert.Equal(2, result.Value.Options.Count);
        Assert.True(result.Value.AllowAddOptions);
        Assert.False(result.Value.AllowMultipleAnswers);
        Assert.NotNull(result.Value.ExpiresAt);

        var persisted = _polls.GetById(result.Value.Id);
        Assert.NotNull(persisted);
        Assert.Equal(2, persisted!.Options.Count);
        Assert.Equal("Sushi", persisted.Options[0].Text);
        Assert.Equal("🍣", persisted.Options[0].Emoji);
    }

    [Fact]
    public void CreatePoll_WithFewerThanTwoOptions_ReturnsFailure()
    {
        var (channel, creator, _, _) = SeedBasicChannelAndUsers();

        var result = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Invalid poll?",
                Options = [new() { Text = "Only One" }]
            },
            creator.Id);

        Assert.False(result.IsSuccess);
        Assert.Equal("INVALID_ARGUMENT", result.Code);
    }

    [Fact]
    public void CreatePoll_InEncryptedChannel_EncryptsOnDiskAndDecryptsForDisplay()
    {
        var (channel, creator, _, _) = SeedBasicChannelAndUsers(isEncrypted: true);
        var plainKey = _crypto.GenerateAesKeyBase64();

        var result = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Secret Question",
                Options =
                [
                    new() { Text = "Secret A" },
                    new() { Text = "Secret B" }
                ]
            },
            creator.Id,
            plainChannelKey: plainKey);

        Assert.True(result.IsSuccess);
        var onDisk = _polls.GetById(result.Value!.Id)!;
        Assert.True(onDisk.IsEncrypted);
        Assert.NotEqual("Secret Question", onDisk.Question);
        Assert.NotEqual("Secret A", onDisk.Options[0].Text);

        var decrypted = _service.DecryptPollForDisplay(onDisk, plainKey);
        Assert.Equal("Secret Question", decrypted.Question);
        Assert.Equal("Secret A", decrypted.Options[0].Text);
        Assert.Equal("Secret B", decrypted.Options[1].Text);
    }

    [Fact]
    public void ToggleVote_SingleChoice_MovesVoteBetweenOptionsAndUntoggles()
    {
        var (channel, creator, voter1, _) = SeedBasicChannelAndUsers();
        var createRes = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Best language?",
                Options =
                [
                    new() { Id = "opt-1", Text = "C#" },
                    new() { Id = "opt-2", Text = "Rust" }
                ],
                AllowMultipleAnswers = false
            },
            creator.Id);

        var pollId = createRes.Value!.Id;

        // Vote for Option 1
        var vote1 = _service.ToggleVote(pollId, "opt-1", voter1.Id);
        Assert.True(vote1.IsSuccess);
        Assert.Contains(voter1.Id, _polls.GetById(pollId)!.Options[0].VoterIds);

        // Switch vote to Option 2 (should remove from Option 1)
        var vote2 = _service.ToggleVote(pollId, "opt-2", voter1.Id);
        Assert.True(vote2.IsSuccess);
        var updated = _polls.GetById(pollId)!;
        Assert.DoesNotContain(voter1.Id, updated.Options[0].VoterIds);
        Assert.Contains(voter1.Id, updated.Options[1].VoterIds);

        // Click Option 2 again to remove vote
        var unvote = _service.ToggleVote(pollId, "opt-2", voter1.Id);
        Assert.True(unvote.IsSuccess);
        updated = _polls.GetById(pollId)!;
        Assert.Empty(updated.Options[0].VoterIds);
        Assert.Empty(updated.Options[1].VoterIds);
    }

    [Fact]
    public void ToggleVote_MultipleChoice_AllowsSelectingMultipleOptions()
    {
        var (channel, creator, voter1, _) = SeedBasicChannelAndUsers();
        var createRes = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Available days?",
                Options =
                [
                    new() { Id = "opt-mon", Text = "Monday" },
                    new() { Id = "opt-tue", Text = "Tuesday" }
                ],
                AllowMultipleAnswers = true
            },
            creator.Id);

        var pollId = createRes.Value!.Id;

        _service.ToggleVote(pollId, "opt-mon", voter1.Id);
        _service.ToggleVote(pollId, "opt-tue", voter1.Id);

        var updated = _polls.GetById(pollId)!;
        Assert.Contains(voter1.Id, updated.Options[0].VoterIds);
        Assert.Contains(voter1.Id, updated.Options[1].VoterIds);
    }

    [Fact]
    public void UpdatePoll_RetainsExistingVoterIds_AndDeduplicatesWhenSwitchingToSingleChoice()
    {
        var (channel, creator, voter1, voter2) = SeedBasicChannelAndUsers();
        var createRes = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Original Question",
                Options =
                [
                    new() { Id = "opt-1", Text = "Option 1" },
                    new() { Id = "opt-2", Text = "Option 2" },
                    new() { Id = "opt-3", Text = "Option 3" }
                ],
                AllowMultipleAnswers = true
            },
            creator.Id);

        var pollId = createRes.Value!.Id;

        // voter1 votes on opt-1 and opt-2; voter2 votes on opt-2
        _service.ToggleVote(pollId, "opt-1", voter1.Id);
        _service.ToggleVote(pollId, "opt-2", voter1.Id);
        _service.ToggleVote(pollId, "opt-2", voter2.Id);

        // Edit poll: rename opt-1, keep opt-2, remove opt-3, add opt-4, and switch to single-choice
        var updateRes = _service.UpdatePoll(
            new ChatPoll
            {
                Id = pollId,
                ChannelId = channel.Id,
                Question = "Updated Question",
                Options =
                [
                    new() { Id = "opt-1", Text = "Option 1 Renamed", Emoji = "🔥" },
                    new() { Id = "opt-2", Text = "Option 2" },
                    new() { Id = "", Text = "Brand New Option 4" }
                ],
                AllowMultipleAnswers = false,
                AllowAddOptions = true
            },
            creator.Id);

        Assert.True(updateRes.IsSuccess);
        var updated = _polls.GetById(pollId)!;
        Assert.Equal("Updated Question", updated.Question);
        Assert.Equal(3, updated.Options.Count);
        Assert.Equal("Option 1 Renamed", updated.Options[0].Text);
        Assert.Equal("🔥", updated.Options[0].Emoji);

        // voter1 voted on opt-1 and opt-2, but since allowMultipleAnswers became false, voter1 keeps their first vote (opt-1) and is removed from opt-2
        Assert.Contains(voter1.Id, updated.Options[0].VoterIds);
        Assert.DoesNotContain(voter1.Id, updated.Options[1].VoterIds);
        // voter2 only voted on opt-2 so they remain on opt-2
        Assert.Contains(voter2.Id, updated.Options[1].VoterIds);
    }

    [Fact]
    public void AddParticipantOption_WhenAllowed_AddsOptionAndAutoVotes()
    {
        var (channel, creator, voter1, _) = SeedBasicChannelAndUsers();
        var createRes = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Movie night?",
                Options =
                [
                    new() { Id = "opt-1", Text = "Interstellar" },
                    new() { Id = "opt-2", Text = "Arrival" }
                ],
                AllowMultipleAnswers = false,
                AllowAddOptions = true
            },
            creator.Id);

        var pollId = createRes.Value!.Id;

        var addRes = _service.AddParticipantOption(pollId, voter1.Id, "Dune", "🏜️");
        Assert.True(addRes.IsSuccess);

        var updated = _polls.GetById(pollId)!;
        Assert.Equal(3, updated.Options.Count);
        var addedOpt = updated.Options[2];
        Assert.Equal("Dune", addedOpt.Text);
        Assert.Equal("🏜️", addedOpt.Emoji);
        Assert.Equal(voter1.Id, addedOpt.AddedByUserId);
        Assert.Contains(voter1.Id, addedOpt.VoterIds);
    }

    [Fact]
    public void SetPollClosed_PreventsSubsequentVotes()
    {
        var (channel, creator, voter1, _) = SeedBasicChannelAndUsers();
        var createRes = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Quick vote",
                Options =
                [
                    new() { Id = "opt-1", Text = "Yes" },
                    new() { Id = "opt-2", Text = "No" }
                ]
            },
            creator.Id);

        var pollId = createRes.Value!.Id;

        var closeRes = _service.SetPollClosed(pollId, creator.Id, isClosed: true);
        Assert.True(closeRes.IsSuccess);
        Assert.True(_polls.GetById(pollId)!.IsClosed);

        var voteRes = _service.ToggleVote(pollId, "opt-1", voter1.Id);
        Assert.False(voteRes.IsSuccess);
        Assert.Equal("POLL_CLOSED", voteRes.Code);
    }

    [Fact]
    public void DeletePoll_EnforcesPermissionsAndDeletesFromRepository()
    {
        var (channel, creator, voter1, _) = SeedBasicChannelAndUsers();
        var createRes = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Delete test",
                Options =
                [
                    new() { Id = "opt-1", Text = "A" },
                    new() { Id = "opt-2", Text = "B" }
                ]
            },
            creator.Id);

        var pollId = createRes.Value!.Id;

        // Non-creator without moderator rights cannot delete
        var forbiddenRes = _service.DeletePoll(pollId, voter1.Id);
        Assert.False(forbiddenRes.IsSuccess);
        Assert.Equal("FORBIDDEN", forbiddenRes.Code);
        Assert.NotNull(_polls.GetById(pollId));

        // Creator can delete
        var okRes = _service.DeletePoll(pollId, creator.Id);
        Assert.True(okRes.IsSuccess);
        Assert.Null(_polls.GetById(pollId));
    }

    [Fact]
    public async Task AnonymousPoll_NeverRecordsVoterIdsInRamOrOnDisk_AndCannotDisableAnonymous()
    {
        var (channel, creator, voter1, voter2) = SeedBasicChannelAndUsers();
        var createRes = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Secret ballot?",
                IsAnonymous = true,
                AllowMultipleAnswers = true,
                AllowAddOptions = true,
                Options =
                [
                    new() { Id = "opt-1", Text = "Option A" },
                    new() { Id = "opt-2", Text = "Option B" }
                ]
            },
            creator.Id);

        Assert.True(createRes.IsSuccess);
        var pollId = createRes.Value!.Id;

        _service.ToggleVote(pollId, "opt-1", voter1.Id);
        _service.ToggleVote(pollId, "opt-1", voter2.Id);
        _service.AddParticipantOption(pollId, voter1.Id, "Option C");

        var inRam = _polls.GetById(pollId)!;
        Assert.Equal(3, inRam.TotalVotes);
        Assert.Equal(2, inRam.Options[0].VoteCount);
        Assert.Equal(0, inRam.Options[1].VoteCount);
        Assert.Equal(1, inRam.Options[2].VoteCount);

        // Verify zero voter IDs or added-by user IDs exist in RAM
        Assert.All(inRam.Options, opt =>
        {
            Assert.Empty(opt.VoterIds);
            Assert.Null(opt.AddedByUserId);
        });

        // Flush persistence and verify the JSON on disk does not contain voter1 or voter2 IDs
        await _persistence.FlushAllAsync();
        var jsonPath = Path.Combine(_testDataDir, "Polls", $"{pollId}.json");
        var rawJson = File.ReadAllText(jsonPath);
        Assert.DoesNotContain(voter1.Id, rawJson);
        Assert.DoesNotContain(voter2.Id, rawJson);

        // Verify anonymous toggle cannot be turned off via UpdatePoll
        var disableAnonAttempt = _service.UpdatePoll(
            new ChatPoll
            {
                Id = pollId,
                ChannelId = channel.Id,
                Question = "Secret ballot?",
                IsAnonymous = false,
                Options = inRam.Options
            },
            creator.Id);

        Assert.False(disableAnonAttempt.IsSuccess);
        Assert.Equal("INVALID_OPERATION", disableAnonAttempt.Code);
        Assert.True(_polls.GetById(pollId)!.IsAnonymous);
    }

    [Fact]
    public void ExtractMessageTokens_AndPreviewFormatter_HandlePollMentionTag()
    {
        var parsed = ChatService.ExtractMessageTokens("Vote here: #[Friday Lunch](poll:poll-abc-123)");
        Assert.Contains("poll-abc-123", parsed.MentionedPollIds);

        var preview = ChatPreviewFormatter.FormatPreviewContent("#[Where to eat?](poll:321)");
        Assert.Equal("📊 Where to eat?", preview);
    }

    [Fact]
    public void GetPollById_And_GetPollsForChannel_EnforceChannelAuthorizationAndExpectedChannelMatch()
    {
        var member = new Employee { Id = "poll-member", FirstName = "Member", LastName = "One", Permissions = [AppPermissions.Chat.Use] };
        var intruder = new Employee { Id = "poll-intruder", FirstName = "Intruder", LastName = "Two", Permissions = [AppPermissions.Chat.Use] };
        _employees.Save(member);
        _employees.Save(intruder);

        var privateGroup = new ChatChannel
        {
            Id = "grp-poll-secret",
            Name = "Secret Group",
            ChannelType = ChatChannelType.Group,
            CreatedById = member.Id,
            ParticipantIds = [member.Id]
        };
        var publicChan = new ChatChannel
        {
            Id = "pub-poll-chan",
            Name = "Public",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true
        };
        _channels.Save(privateGroup);
        _channels.Save(publicChan);

        var createRes = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = privateGroup.Id,
                Question = "Confidential roadmap vote?",
                Options =
                [
                    new() { Text = "Plan A" },
                    new() { Text = "Plan B" }
                ]
            },
            member.Id);
        Assert.True(createRes.IsSuccess);
        var pollId = createRes.Value!.Id;

        // Authorized participant with matching expectedChannelId succeeds
        Assert.NotNull(_service.GetPollById(pollId, member.Id, expectedChannelId: privateGroup.Id));
        Assert.Single(_service.GetPollsForChannel(privateGroup.Id, member.Id));

        // Empty user or unauthorized non-participant gets null / empty
        Assert.Null(_service.GetPollById(pollId, ""));
        Assert.Null(_service.GetPollById(pollId, intruder.Id));
        Assert.Empty(_service.GetPollsForChannel(privateGroup.Id, intruder.Id));

        // Cross-channel poll card spoofing (poll from privateGroup embedded in publicChan) returns null even for member!
        Assert.Null(_service.GetPollById(pollId, member.Id, expectedChannelId: publicChan.Id));
        Assert.Null(_service.GetPollById(pollId, intruder.Id, expectedChannelId: publicChan.Id));
    }

    [Fact]
    public void CreatePoll_And_UpdatePoll_ZeroForgedVotesAndEnforceServerSideAddedByUserId()
    {
        var (channel, creator, voter1, voter2) = SeedBasicChannelAndUsers();

        var createRes = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Rigged election?",
                Options =
                [
                    new()
                    {
                        Id = "opt-a",
                        Text = "Option A",
                        VoterIds = [voter1.Id, voter2.Id, "fake-user"],
                        AnonymousVoteCount = 999,
                        AddedByUserId = voter2.Id
                    },
                    new()
                    {
                        Id = "opt-b",
                        Text = "Option B",
                        VoterIds = ["another-fake"],
                        AnonymousVoteCount = 42,
                        AddedByUserId = "spoofed-author"
                    }
                ]
            },
            creator.Id);

        Assert.True(createRes.IsSuccess);
        var created = _polls.GetById(createRes.Value!.Id)!;
        Assert.All(created.Options, opt =>
        {
            Assert.Empty(opt.VoterIds);
            Assert.Equal(0, opt.AnonymousVoteCount);
            Assert.Equal(creator.Id, opt.AddedByUserId);
        });

        // Cast one legitimate vote on opt-a
        Assert.True(_service.ToggleVote(created.Id, "opt-a", voter1.Id).IsSuccess);

        // Attempt to stuff votes on both existing opt-a and a newly added opt-c during UpdatePoll
        var updateRes = _service.UpdatePoll(
            new ChatPoll
            {
                Id = created.Id,
                ChannelId = channel.Id,
                Question = "Rigged election?",
                Options =
                [
                    new()
                    {
                        Id = "opt-a",
                        Text = "Option A",
                        VoterIds = [voter1.Id, voter2.Id, "forged-voter"],
                        AnonymousVoteCount = 500
                    },
                    new()
                    {
                        Id = "opt-b",
                        Text = "Option B"
                    },
                    new()
                    {
                        Id = "forged-new-id",
                        Text = "Option C (New)",
                        VoterIds = [voter2.Id],
                        AnonymousVoteCount = 123,
                        AddedByUserId = voter2.Id
                    }
                ]
            },
            creator.Id);

        Assert.True(updateRes.IsSuccess);
        var updated = _polls.GetById(created.Id)!;
        // Existing opt-a retains ONLY voter1's legitimate vote
        Assert.Single(updated.Options[0].VoterIds);
        Assert.Contains(voter1.Id, updated.Options[0].VoterIds);
        Assert.Equal(0, updated.Options[0].AnonymousVoteCount);

        // Brand-new Option C starts with 0 votes and AddedByUserId = creator.Id
        Assert.Empty(updated.Options[2].VoterIds);
        Assert.Equal(0, updated.Options[2].AnonymousVoteCount);
        Assert.Equal(creator.Id, updated.Options[2].AddedByUserId);
    }

    [Fact]
    public void EncryptedChannelPolls_RequirePlainKeyAndChannelKeyMembership_OnCreateUpdateAndAddOption()
    {
        var (channel, creator, voter1, _) = SeedBasicChannelAndUsers(isEncrypted: true);
        var outsiderWithPublicAccess = new Employee
        {
            Id = "emp-no-enc-key",
            FirstName = "NoKey",
            LastName = "User",
            EncryptedPrivateKey = "has-personal-vault",
            Permissions = [AppPermissions.Chat.Use]
        };
        _employees.Save(outsiderWithPublicAccess);

        var plainKey = _crypto.GenerateAesKeyBase64();

        // Missing plainChannelKey fails with VAULT_LOCKED
        var missingKeyCreate = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Encrypted?",
                Options = [new() { Text = "Yes" }, new() { Text = "No" }]
            },
            creator.Id,
            plainChannelKey: null);
        Assert.False(missingKeyCreate.IsSuccess);
        Assert.Equal("VAULT_LOCKED", missingKeyCreate.Code);

        // User lacking an entry in channel.EncryptedChannelKeys fails with KEY_NOT_FOUND
        var unkeyedCreate = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Injected key?",
                Options = [new() { Text = "Yes" }, new() { Text = "No" }]
            },
            outsiderWithPublicAccess.Id,
            plainChannelKey: plainKey);
        Assert.False(unkeyedCreate.IsSuccess);
        Assert.Equal("KEY_NOT_FOUND", unkeyedCreate.Code);

        // Authorized creator with key creates poll with AllowAddOptions = true
        var validCreate = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Valid Encrypted Poll",
                AllowAddOptions = true,
                Options = [new() { Text = "A" }, new() { Text = "B" }]
            },
            creator.Id,
            plainChannelKey: plainKey);
        Assert.True(validCreate.IsSuccess);
        var poll = validCreate.Value!;

        // AddParticipantOption without plainKey or without EncryptedChannelKeys entry is rejected
        Assert.Equal("VAULT_LOCKED", _service.AddParticipantOption(poll.Id, voter1.Id, "C", plainChannelKey: null).Code);
        Assert.Equal("KEY_NOT_FOUND", _service.AddParticipantOption(poll.Id, outsiderWithPublicAccess.Id, "C", plainChannelKey: plainKey).Code);
        Assert.True(_service.AddParticipantOption(poll.Id, voter1.Id, "C", plainChannelKey: plainKey).IsSuccess);
    }

    [Fact]
    public void OrphanedChannelAndSuspendedUsers_FailClosedOnPollMutations_WhileSuspendedCanStillRead()
    {
        var (channel, creator, voter1, _) = SeedBasicChannelAndUsers();
        var suspended = new Employee
        {
            Id = "emp-poll-suspended",
            FirstName = "Suspended",
            LastName = "Reader",
            IsAdmin = true,
            IsSuspended = true
        };
        _employees.Save(suspended);

        var createRes = _service.CreatePoll(
            new ChatPoll
            {
                ChannelId = channel.Id,
                Question = "Read-only for suspended?",
                AllowAddOptions = true,
                Options = [new() { Id = "o1", Text = "Yes" }, new() { Id = "o2", Text = "No" }]
            },
            creator.Id);
        var poll = createRes.Value!;

        // Suspended user can read poll in accessible channel, but cannot create, edit, vote, add option, close, or delete
        Assert.NotNull(_service.GetPollById(poll.Id, suspended.Id, channel.Id));
        Assert.False(_service.CanUserModifyPoll(poll, suspended));
        Assert.False(_service.CreatePoll(new ChatPoll { ChannelId = channel.Id, Question = "Q?", Options = [new() { Text = "1" }, new() { Text = "2" }] }, suspended.Id).IsSuccess);
        Assert.False(_service.UpdatePoll(poll, suspended.Id).IsSuccess);
        Assert.False(_service.ToggleVote(poll.Id, "o1", suspended.Id).IsSuccess);
        Assert.False(_service.AddParticipantOption(poll.Id, suspended.Id, "Maybe").IsSuccess);
        Assert.False(_service.SetPollClosed(poll.Id, suspended.Id, true).IsSuccess);
        Assert.False(_service.DeletePoll(poll.Id, suspended.Id).IsSuccess);

        // If the underlying channel is deleted (orphaned poll), all read/modify/vote/add-option operations fail closed
        _channels.Delete(channel.Id);
        Assert.Null(_service.GetPollById(poll.Id, creator.Id));
        Assert.False(_service.CanUserModifyPoll(poll, creator));
        Assert.False(_service.ToggleVote(poll.Id, "o1", voter1.Id).IsSuccess);
        Assert.False(_service.AddParticipantOption(poll.Id, voter1.Id, "Orphan Opt").IsSuccess);
    }

    [Fact]
    public void ChatModerator_CannotEditCloseOrDeleteAdminPeerModeratorOrDirectGroupPolls()
    {
        var admin = new Employee { Id = "emp-poll-adm", FirstName = "Admin", IsActive = true, IsAdmin = true };
        var mod1 = new Employee { Id = "emp-poll-mod1", FirstName = "Mod1", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Chat.Moderator] };
        var mod2 = new Employee { Id = "emp-poll-mod2", FirstName = "Mod2", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Chat.Moderator] };
        var regular = new Employee { Id = "emp-poll-reg", FirstName = "Reg", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        _employees.Save(admin);
        _employees.Save(mod1);
        _employees.Save(mod2);
        _employees.Save(regular);

        var genChan = new ChatChannel { Id = "chan-poll-gen", Name = "General", ChannelType = ChatChannelType.General };
        var dmChan = new ChatChannel { Id = "chan-poll-dm", Name = "DM", ChannelType = ChatChannelType.Direct, ParticipantIds = [regular.Id, mod1.Id] };
        _channels.Save(genChan);
        _channels.Save(dmChan);

        var adminPoll = _service.CreatePoll(new ChatPoll { ChannelId = genChan.Id, Question = "Admin Q?", Options = [new() { Id = "a1", Text = "Y" }, new() { Id = "a2", Text = "N" }] }, admin.Id).Value!;
        var peerModPoll = _service.CreatePoll(new ChatPoll { ChannelId = genChan.Id, Question = "Mod2 Q?", Options = [new() { Id = "m1", Text = "Y" }, new() { Id = "m2", Text = "N" }] }, mod2.Id).Value!;
        var regPublicPoll = _service.CreatePoll(new ChatPoll { ChannelId = genChan.Id, Question = "Reg Q?", Options = [new() { Id = "r1", Text = "Y" }, new() { Id = "r2", Text = "N" }] }, regular.Id).Value!;
        var dmPoll = _service.CreatePoll(new ChatPoll { ChannelId = dmChan.Id, Question = "DM Q?", Options = [new() { Id = "d1", Text = "Y" }, new() { Id = "d2", Text = "N" }] }, regular.Id).Value!;

        // Non-admin Chat.Moderator cannot modify/close/delete Admin, peer Moderator, or DM polls
        Assert.False(_service.CanUserModifyPoll(adminPoll, mod1));
        Assert.False(_service.CanUserModifyPoll(peerModPoll, mod1));
        Assert.False(_service.CanUserModifyPoll(dmPoll, mod1));
        Assert.False(_service.UpdatePoll(adminPoll, mod1.Id).IsSuccess);
        Assert.False(_service.SetPollClosed(peerModPoll.Id, mod1.Id, true).IsSuccess);
        Assert.False(_service.DeletePoll(dmPoll.Id, mod1.Id).IsSuccess);

        // Non-admin Chat.Moderator CAN close/delete regular member's public poll, but CANNOT rewrite its text via UpdatePoll
        Assert.True(_service.CanUserModifyPoll(regPublicPoll, mod1));
        Assert.False(_service.CanUserEditPoll(regPublicPoll, mod1));
        Assert.False(_service.UpdatePoll(regPublicPoll, mod1.Id).IsSuccess);
        Assert.True(_service.SetPollClosed(regPublicPoll.Id, mod1.Id, true).IsSuccess);
    }

    [Fact]
    public void GetActiveMentionablePollsForUser_FiltersExpiredAndEnforcesCrossPostPermissionsAndDmPrivacy()
    {
        var creator = new Employee { Id = "cp-creator", FirstName = "Alex", LastName = "Creator", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        var peer = new Employee { Id = "cp-peer", FirstName = "Sam", LastName = "Peer", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        var moderator = new Employee { Id = "cp-mod", FirstName = "Jordan", LastName = "Mod", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Chat.Moderator] };
        var admin = new Employee { Id = "cp-admin", FirstName = "Taylor", LastName = "Admin", IsActive = true, IsAdmin = true };
        var outsider = new Employee { Id = "cp-out", FirstName = "Morgan", LastName = "Out", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        foreach (var e in new[] { creator, peer, moderator, admin, outsider })
        {
            _employees.Save(e);
        }

        var chanA = new ChatChannel { Id = "cp-chan-a", Name = "General", ChannelType = ChatChannelType.General, IsDefaultGeneral = true };
        var chanB = new ChatChannel { Id = "cp-chan-b", Name = "Events", ChannelType = ChatChannelType.General };
        var privateDm = new ChatChannel { Id = "cp-dm", Name = "DM", ChannelType = ChatChannelType.Direct, ParticipantIds = [creator.Id, peer.Id] };
        var privateGroup = new ChatChannel { Id = "cp-grp", Name = "Secret Team", ChannelType = ChatChannelType.Group, CreatedById = creator.Id, ParticipantIds = [creator.Id] };
        foreach (var ch in new[] { chanA, chanB, privateDm, privateGroup })
        {
            _channels.Save(ch);
        }

        var activeInA = _service.CreatePoll(new ChatPoll
        {
            ChannelId = chanA.Id,
            Question = "Active General Poll",
            Options = [new() { Text = "Yes" }, new() { Text = "No" }]
        }, creator.Id).Value!;

        var closedInA = _service.CreatePoll(new ChatPoll
        {
            ChannelId = chanA.Id,
            Question = "Closed General Poll",
            Options = [new() { Text = "Yes" }, new() { Text = "No" }]
        }, creator.Id).Value!;
        Assert.True(_service.SetPollClosed(closedInA.Id, creator.Id, true).IsSuccess);

        var expiredInA = _service.CreatePoll(new ChatPoll
        {
            ChannelId = chanA.Id,
            Question = "Expired General Poll",
            ExpiresAt = DateTime.UtcNow.AddMinutes(-5),
            Options = [new() { Text = "Yes" }, new() { Text = "No" }]
        }, creator.Id).Value!;

        var dmPoll = _service.CreatePoll(new ChatPoll
        {
            ChannelId = privateDm.Id,
            Question = "Private DM Poll",
            Options = [new() { Text = "A" }, new() { Text = "B" }]
        }, creator.Id).Value!;

        var secretGroupPoll = _service.CreatePoll(new ChatPoll
        {
            ChannelId = privateGroup.Id,
            Question = "Secret Group Poll",
            Options = [new() { Text = "1" }, new() { Text = "2" }]
        }, creator.Id).Value!;

        // Creator in chanB sees active polls from chanA, DM, and privateGroup, but NEVER closed or expired polls
        var creatorSuggestions = _service.GetActiveMentionablePollsForUser(chanB.Id, creator.Id);
        Assert.Contains(creatorSuggestions, s => s.Poll.Id == activeInA.Id && !s.IsFromCurrentChannel && s.OriginChannelName == "General");
        Assert.Contains(creatorSuggestions, s => s.Poll.Id == dmPoll.Id);
        Assert.Contains(creatorSuggestions, s => s.Poll.Id == secretGroupPoll.Id);
        Assert.DoesNotContain(creatorSuggestions, s => s.Poll.Id == closedInA.Id);
        Assert.DoesNotContain(creatorSuggestions, s => s.Poll.Id == expiredInA.Id);

        // Regular non-creator peer in chanB cannot cross-post polls from other channels, but CAN see activeInA when inside chanA
        Assert.Empty(_service.GetActiveMentionablePollsForUser(chanB.Id, peer.Id));
        var peerInChanA = _service.GetActiveMentionablePollsForUser(chanA.Id, peer.Id);
        Assert.Single(peerInChanA);
        Assert.Equal(activeInA.Id, peerInChanA[0].Poll.Id);
        Assert.True(peerInChanA[0].IsFromCurrentChannel);

        // Admin and Moderator in chanB see activeInA (public channel) but NEVER private DM or inaccessible secretGroup polls
        var modSuggestions = _service.GetActiveMentionablePollsForUser(chanB.Id, moderator.Id);
        Assert.Single(modSuggestions);
        Assert.Equal(activeInA.Id, modSuggestions[0].Poll.Id);

        var adminSuggestions = _service.GetActiveMentionablePollsForUser(chanB.Id, admin.Id);
        Assert.Single(adminSuggestions);
        Assert.Equal(activeInA.Id, adminSuggestions[0].Poll.Id);
    }

    [Fact]
    public async Task CrossPostedPoll_AllowsTargetChannelMembersToViewVoteAndAddOptions_WithUnifiedResultsAndDiskPersistence()
    {
        var creator = new Employee { Id = "xp-creator", FirstName = "Alex", LastName = "Creator", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        var targetMember = new Employee { Id = "xp-target", FirstName = "Jamie", LastName = "Target", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        var outsider = new Employee { Id = "xp-out", FirstName = "Casey", LastName = "Out", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        foreach (var e in new[] { creator, targetMember, outsider })
        {
            _employees.Save(e);
        }

        var originGroup = new ChatChannel { Id = "xp-origin", Name = "Core Group", ChannelType = ChatChannelType.Group, CreatedById = creator.Id, ParticipantIds = [creator.Id] };
        var targetGroup = new ChatChannel { Id = "xp-target-ch", Name = "Ops Group", ChannelType = ChatChannelType.Group, CreatedById = creator.Id, ParticipantIds = [creator.Id, targetMember.Id] };
        var thirdGroup = new ChatChannel { Id = "xp-third-ch", Name = "Third Group", ChannelType = ChatChannelType.Group, CreatedById = targetMember.Id, ParticipantIds = [targetMember.Id] };
        foreach (var ch in new[] { originGroup, targetGroup, thirdGroup })
        {
            _channels.Save(ch);
        }

        var poll = _service.CreatePoll(new ChatPoll
        {
            ChannelId = originGroup.Id,
            Question = "Deploy window?",
            AllowAddOptions = true,
            Options = [new() { Id = "opt-am", Text = "Morning" }, new() { Id = "opt-pm", Text = "Afternoon" }]
        }, creator.Id).Value!;

        // Before cross-posting, targetMember cannot view or vote
        Assert.Null(_service.GetPollById(poll.Id, targetMember.Id, targetGroup.Id));
        Assert.Equal("FORBIDDEN", _service.ToggleVote(poll.Id, "opt-am", targetMember.Id, targetGroup.Id).Code);

        // Creator cross-posts to targetGroup
        Assert.True(_service.SharePollWithChannel(poll.Id, creator.Id, targetGroup.Id).IsSuccess);

        // targetMember (not in originGroup) can view, vote, check voted options, and add a participant option via targetGroup
        var loadedForTarget = _service.GetPollById(poll.Id, targetMember.Id, targetGroup.Id);
        Assert.NotNull(loadedForTarget);
        Assert.Contains(targetGroup.Id, loadedForTarget!.SharedWithChannelIds);

        Assert.True(_service.ToggleVote(poll.Id, "opt-am", targetMember.Id, targetGroup.Id).IsSuccess);
        Assert.True(_service.ToggleVote(poll.Id, "opt-am", creator.Id, originGroup.Id).IsSuccess);
        Assert.Contains("opt-am", _service.GetUserVotedOptionIds(poll.Id, targetMember.Id, targetGroup.Id));

        var addOptRes = _service.AddParticipantOption(poll.Id, targetMember.Id, "Evening", viewingChannelId: targetGroup.Id);
        Assert.True(addOptRes.IsSuccess);
        Assert.Equal(3, addOptRes.Value!.Options.Count);

        // Outsider with access to neither channel is still denied
        Assert.Null(_service.GetPollById(poll.Id, outsider.Id, targetGroup.Id));
        Assert.Equal("FORBIDDEN", _service.ToggleVote(poll.Id, "opt-am", outsider.Id, targetGroup.Id).Code);

        // Non-creator regular member cannot cross-post further to thirdGroup
        Assert.Equal("FORBIDDEN", _service.SharePollWithChannel(poll.Id, targetMember.Id, thirdGroup.Id).Code);

        // Verify disk persistence after reload
        await _persistence.FlushAllAsync();
        var reloadedRepo = new ChatPollRepository(_persistence, _config);
        var persisted = reloadedRepo.GetById(poll.Id);
        Assert.NotNull(persisted);
        Assert.Contains(targetGroup.Id, persisted!.SharedWithChannelIds);
        Assert.Equal(3, persisted.Options.Count);
        Assert.Equal(2, persisted.TotalVotes);

        // Closing the poll blocks cross-posting to any new channel
        Assert.True(_service.SetPollClosed(poll.Id, creator.Id, true).IsSuccess);
        var fourthChan = new ChatChannel { Id = "xp-fourth", Name = "Fourth", ChannelType = ChatChannelType.General };
        _channels.Save(fourthChan);
        Assert.Equal("POLL_CLOSED", _service.SharePollWithChannel(poll.Id, creator.Id, fourthChan.Id).Code);
    }

    [Fact]
    public void EncryptedPoll_PerPollDek_CrossPostsAcrossEncryptedAndUnencryptedChannels_AndMigratesLegacyPoll()
    {
        var companyProfiles = new Spokes_Server.Core.Data.Repositories.Core.CompanyProfileRepository(_persistence, _config);
        var serverConfigs = new Spokes_Server.Core.Data.Repositories.Core.ServerConfigRepository(_persistence, _config);
        var escrowService = new ServerEscrowService(companyProfiles, serverConfigs, _crypto, configuration: _config);
        escrowService.Initialize();
        Assert.True(escrowService.IsEscrowAvailable);

        var commContext = new Mock<CommunicationContext>();
        commContext.Setup(c => c.ChatPolls).Returns(_polls);
        commContext.Setup(c => c.ChatChannels).Returns(_channels);
        var hrContext = new Mock<HrContext>();
        hrContext.Setup(h => h.Employees).Returns(_employees);
        hrContext.Setup(h => h.Teams).Returns(_teams);

        var pollService = new PollService(
            commContext.Object,
            hrContext.Object,
            chatState: _chatState,
            crypto: _crypto,
            escrowService: escrowService);

        var (creatorPub, creatorPriv) = _crypto.GenerateRsaKeyPair();
        var (targetPub, targetPriv) = _crypto.GenerateRsaKeyPair();

        var creator = new Employee { Id = "dek-creator", FirstName = "Alex", LastName = "Enc", IsActive = true, PublicKey = creatorPub, EncryptedPrivateKey = "v", Permissions = [AppPermissions.Chat.Use] };
        var targetMember = new Employee { Id = "dek-target", FirstName = "Robin", LastName = "Enc", IsActive = true, PublicKey = targetPub, EncryptedPrivateKey = "v", Permissions = [AppPermissions.Chat.Use] };
        var plainMember = new Employee { Id = "dek-plain", FirstName = "Devon", LastName = "Plain", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        foreach (var e in new[] { creator, targetMember, plainMember })
        {
            _employees.Save(e);
        }

        var keyA = _crypto.GenerateAesKeyBase64();
        var keyB = _crypto.GenerateAesKeyBase64();

        var encChanA = new ChatChannel
        {
            Id = "dek-chan-a",
            Name = "Secure A",
            ChannelType = ChatChannelType.Group,
            CreatedById = creator.Id,
            ParticipantIds = [creator.Id],
            IsEncrypted = true,
            EncryptedChannelKeys = new Dictionary<string, string>
            {
                [creator.Id] = _crypto.EncryptRsa(keyA, creatorPub)
            }
        };
        var encChanB = new ChatChannel
        {
            Id = "dek-chan-b",
            Name = "Secure B",
            ChannelType = ChatChannelType.Group,
            CreatedById = creator.Id,
            ParticipantIds = [creator.Id, targetMember.Id],
            IsEncrypted = true,
            EncryptedChannelKeys = new Dictionary<string, string>
            {
                [creator.Id] = _crypto.EncryptRsa(keyB, creatorPub),
                [targetMember.Id] = _crypto.EncryptRsa(keyB, targetPub)
            }
        };
        var plainChanC = new ChatChannel
        {
            Id = "dek-chan-c",
            Name = "Public C",
            ChannelType = ChatChannelType.General,
            IsEncrypted = false
        };
        foreach (var ch in new[] { encChanA, encChanB, plainChanC })
        {
            _channels.Save(ch);
        }

        // 1. New encrypted poll uses per-poll DEK wrapped in EncryptedPollKeys
        var created = pollService.CreatePoll(new ChatPoll
        {
            ChannelId = encChanA.Id,
            Question = "Encrypted Launch Date?",
            AllowAddOptions = true,
            Options = [new() { Text = "Monday" }, new() { Text = "Tuesday" }]
        }, creator.Id, plainChannelKey: keyA).Value!;

        Assert.True(created.IsEncrypted);
        Assert.True(created.EncryptedPollKeys.ContainsKey($"Channel_{encChanA.Id}"));
        Assert.True(created.EncryptedPollKeys.ContainsKey(creator.Id));
        Assert.NotEqual("Encrypted Launch Date?", created.Question);
        Assert.Equal("Encrypted Launch Date?", pollService.DecryptPollForDisplay(created, keyA).Question);

        // 2. Cross-post to encChanB: targetMember decrypts with keyB and adds option readable by creator in encChanA
        Assert.True(pollService.SharePollWithChannel(created.Id, creator.Id, encChanB.Id, creatorPriv).IsSuccess);
        var loadedB = pollService.GetPollById(created.Id, targetMember.Id, encChanB.Id)!;
        var displayB = pollService.DecryptPollForDisplay(loadedB, encChanB.Id, keyB, targetMember.Id, targetPriv);
        Assert.Equal("Encrypted Launch Date?", displayB.Question);

        Assert.True(pollService.AddParticipantOption(created.Id, targetMember.Id, "Wednesday", plainChannelKey: keyB, viewingChannelId: encChanB.Id, userPrivateKey: targetPriv).IsSuccess);
        var reloadedA = pollService.GetPollById(created.Id, creator.Id, encChanA.Id)!;
        var displayA = pollService.DecryptPollForDisplay(reloadedA, encChanA.Id, keyA, creator.Id, creatorPriv);
        Assert.Contains(displayA.Options, o => o.Text == "Wednesday");

        // 3. Cross-post to plainChanC: wraps DEK under Escrow so plainMember can read without a vault
        Assert.True(pollService.SharePollWithChannel(created.Id, creator.Id, plainChanC.Id, creatorPriv).IsSuccess);
        var loadedC = pollService.GetPollById(created.Id, plainMember.Id, plainChanC.Id)!;
        Assert.True(loadedC.EncryptedPollKeys.ContainsKey("Escrow"));
        var displayC = pollService.DecryptPollForDisplay(loadedC, plainChanC.Id, viewingChannelKey: null, plainMember.Id);
        Assert.Equal("Encrypted Launch Date?", displayC.Question);

        // Unsharing plainChanC removes Escrow when no unencrypted channels remain
        Assert.True(pollService.UnsharePollWithChannel(created.Id, creator.Id, plainChanC.Id).IsSuccess);
        Assert.False(_polls.GetById(created.Id)!.EncryptedPollKeys.ContainsKey("Escrow"));

        // 4. Legacy encrypted poll (EncryptedPollKeys empty, encrypted directly with keyA) migrates in-place to a DEK on cross-post
        var legacyPoll = new ChatPoll
        {
            Id = "legacy-enc-poll",
            ChannelId = encChanA.Id,
            CreatorId = creator.Id,
            Question = _crypto.EncryptAes("Legacy Secret?", keyA),
            IsEncrypted = true,
            EncryptedPollKeys = [],
            Options =
            [
                new() { Id = "l1", Text = _crypto.EncryptAes("Opt 1", keyA) },
                new() { Id = "l2", Text = _crypto.EncryptAes("Opt 2", keyA) }
            ]
        };
        _polls.Save(legacyPoll);

        Assert.Equal("Legacy Secret?", pollService.DecryptPollForDisplay(legacyPoll, keyA).Question);
        Assert.True(pollService.SharePollWithChannel(legacyPoll.Id, creator.Id, encChanB.Id, creatorPriv).IsSuccess);

        var migrated = _polls.GetById(legacyPoll.Id)!;
        Assert.True(migrated.EncryptedPollKeys.ContainsKey($"Channel_{encChanA.Id}"));
        Assert.True(migrated.EncryptedPollKeys.ContainsKey($"Channel_{encChanB.Id}"));
        // Ensure origin channel keyA was NOT wrapped into encChanB (DEK != keyA)
        var unwrappedForB = _crypto.DecryptAes(migrated.EncryptedPollKeys[$"Channel_{encChanB.Id}"], keyB);
        Assert.NotEqual(keyA, unwrappedForB);
        Assert.Equal("Legacy Secret?", pollService.DecryptPollForDisplay(migrated, encChanA.Id, keyA, creator.Id, creatorPriv).Question);
        Assert.Equal("Legacy Secret?", pollService.DecryptPollForDisplay(migrated, encChanB.Id, keyB, targetMember.Id, targetPriv).Question);
    }

    [Theory]
    [InlineData("poll", "poll-1", "[Urgent] Friday Lunch?", "#[(Urgent) Friday Lunch?](poll:poll-1)")]
    [InlineData("Poll", "poll-2", "Line 1\nLine 2 #3", "#[Line 1 Line 2 #3](poll:poll-2)")]
    [InlineData("event", "evt-1", "Sprint [Q2] Review", "#[Sprint (Q2) Review](event:evt-1)")]
    [InlineData("album", "alb-1", "Trip [2026]", "#[Trip (2026)](album:alb-1)")]
    public void ChatEntityTagHelper_SanitizesBracketsNewlinesAndRoundTripsCaseInsensitively(
        string type,
        string id,
        string rawTitle,
        string expectedFormatted)
    {
        var formatted = ChatEntityTagHelper.FormatTag(type, id, rawTitle);
        Assert.Equal(expectedFormatted, formatted);

        var parsed = ChatService.ExtractMessageTokens($"Check this {formatted}");
        var normalizedType = type.ToLowerInvariant();
        if (normalizedType == "poll") Assert.Contains(id, parsed.MentionedPollIds);
        if (normalizedType == "event") Assert.Contains(id, parsed.MentionedEventIds);
        if (normalizedType == "album") Assert.Contains(id, parsed.MentionedAlbumIds);

        // Case-insensitive extraction even if raw text has capitalized type (e.g. mobile autocapitalize)
        var mixedCaseParsed = ChatService.ExtractMessageTokens($"#[Any Title]({type.ToUpperInvariant()}:{id})");
        if (normalizedType == "poll") Assert.Contains(id, mixedCaseParsed.MentionedPollIds);
        if (normalizedType == "event") Assert.Contains(id, mixedCaseParsed.MentionedEventIds);
        if (normalizedType == "album") Assert.Contains(id, mixedCaseParsed.MentionedAlbumIds);
    }

    [Fact]
    public void ChatComposer_BuildMessageContentWithPendingAttachments_AppendsSanitizedEntityTagsAndGifs()
    {
        var content = Spokes_Server.Components.Pages.Chat.ChatComposer.BuildMessageContentWithPendingAttachments(
            "Vote now!",
            ["https://media.tenor.com/a.gif"],
            [("poll", "p-123", "[Team] Lunch?"), ("event", "e-456", "Kickoff")]);

        Assert.Equal(
            "Vote now! #[(Team) Lunch?](poll:p-123) #[Kickoff](event:e-456)\n![GIF](https://media.tenor.com/a.gif)",
            content);

        var tokens = ChatService.ExtractMessageTokens(content);
        Assert.Contains("p-123", tokens.MentionedPollIds);
        Assert.Contains("e-456", tokens.MentionedEventIds);
    }

    public void Dispose()
    {
        _persistence.Dispose();
        if (Directory.Exists(_testDataDir))
        {
            try
            {
                Directory.Delete(_testDataDir, recursive: true);
            }
            catch
            {
                // Ignore cleanup contention in temp directory
            }
        }
    }
}
