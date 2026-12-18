using System.Text.Json;
using Spokes_Server.Core.Models.HR;
using Xunit;

namespace Spokes_Server.Tests.Core.Models.HR;

public class VoiceUserSettingsTests
{
    [Fact]
    public void VoiceUserSettings_LegacyJsonWithoutAutoVolumeFields_DefaultsToEnabled()
    {
        const string legacyPascalJson = """{"MasterVolume":115,"ParticipantVolumes":{"u1":90},"VoiceSensitivity":40}""";
        var fromPascal = JsonSerializer.Deserialize<VoiceUserSettings>(legacyPascalJson, VoiceUserSettings.JsonOptions);
        Assert.NotNull(fromPascal);
        Assert.Equal(115.0, fromPascal.MasterVolume);
        Assert.Equal(40.0, fromPascal.VoiceSensitivity);
        Assert.Equal(90.0, fromPascal.ParticipantVolumes["u1"]);
        Assert.True(fromPascal.AutoGainControl);
        Assert.True(fromPascal.IncomingVoiceNormalization);

        const string camelJson = """{"masterVolume":85,"autoGainControl":false,"incomingVoiceNormalization":false}""";
        var fromCamel = JsonSerializer.Deserialize<VoiceUserSettings>(camelJson, VoiceUserSettings.JsonOptions);
        Assert.NotNull(fromCamel);
        Assert.Equal(85.0, fromCamel.MasterVolume);
        Assert.False(fromCamel.AutoGainControl);
        Assert.False(fromCamel.IncomingVoiceNormalization);
    }
}
