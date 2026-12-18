namespace Spokes_Server.Tests.Core.Models.Core;

using Spokes_Server.Core.Models.Core;

public class UploadProgressStateTests
{
    [Fact]
    public void OnStateChanged_FiresOnlyWhenPropertyValueChanges()
    {
        var state = new UploadProgressState();
        var eventFiredCount = 0;
        state.OnStateChanged += () => eventFiredCount++;

        // Progress: unchanged default does not fire, changed fires once, repeated same value does not fire
        state.Progress = 0.0;
        Assert.Equal(0, eventFiredCount);
        state.Progress = 45.5;
        Assert.Equal(45.5, state.Progress);
        Assert.Equal(1, eventFiredCount);
        state.Progress = 45.5;
        Assert.Equal(1, eventFiredCount);

        // StatusText: unchanged default does not fire, changed fires once, repeated same value does not fire
        state.StatusText = "Uploading...";
        Assert.Equal(1, eventFiredCount);
        state.StatusText = "Compressing files...";
        Assert.Equal("Compressing files...", state.StatusText);
        Assert.Equal(2, eventFiredCount);
        state.StatusText = "Compressing files...";
        Assert.Equal(2, eventFiredCount);

        // IsUploading: unchanged default does not fire, changed fires once, repeated same value does not fire
        state.IsUploading = false;
        Assert.Equal(2, eventFiredCount);
        state.IsUploading = true;
        Assert.True(state.IsUploading);
        Assert.Equal(3, eventFiredCount);
        state.IsUploading = true;
        Assert.Equal(3, eventFiredCount);
    }

    [Fact]
    public void Properties_WhenNoSubscribers_ChangingValuesDoesNotThrow()
    {
        var state = new UploadProgressState();

        var exception = Record.Exception(() =>
        {
            state.Progress = 80.0;
            state.StatusText = "Finalizing...";
            state.IsUploading = true;
        });

        Assert.Null(exception);
        Assert.Equal(80.0, state.Progress);
        Assert.Equal("Finalizing...", state.StatusText);
        Assert.True(state.IsUploading);
    }
}
