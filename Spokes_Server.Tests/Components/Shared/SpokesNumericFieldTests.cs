using Bunit;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Components.Shared;
using Xunit;

namespace Spokes_Server.Tests.Components.Shared;

public class SpokesNumericFieldTests : BunitContext, IAsyncLifetime
{
    public SpokesNumericFieldTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync() => await base.DisposeAsync();

    [Theory]
    [InlineData(" ")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void OptionalInt_WhitespaceInput_NormalizesToNullWithoutError(string whitespace)
    {
        int? boundValue = null;
        var cut = Render<SpokesNumericField<int?>>(p => p
            .Add(x => x.Label, "Max Uses")
            .Add(x => x.Min, 1)
            .Add(x => x.Clearable, true)
            .Add(x => x.Placeholder, "Any")
            .Add(x => x.Value, boundValue)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, v => boundValue = v)));

        cut.Find("input").Change(whitespace);
        cut.Find("input").Blur();

        Assert.Null(boundValue);
        Assert.True(string.IsNullOrEmpty(cut.Find("input").GetAttribute("value")));
        Assert.False(cut.Instance.ConversionError);
        Assert.False(cut.Instance.HasErrors);
        Assert.Empty(cut.Instance.ValidationErrors);
    }

    [Fact]
    public void OptionalInt_WithPriorValidValue_WhitespaceThenBlur_ClearsToNullWithoutError()
    {
        var cut = Render<BindValueTestHost<int?>>(p => p
            .Add(x => x.InitialValue, 10)
            .Add(x => x.Min, 1));

        var field = cut.FindComponent<SpokesNumericField<int?>>();
        field.Find("input").Change(" ");
        field.Find("input").Blur();

        Assert.Null(cut.Instance.CurrentValue);
        Assert.True(string.IsNullOrEmpty(field.Find("input").GetAttribute("value")));
        Assert.False(field.Instance.ConversionError);
        Assert.False(field.Instance.HasErrors);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("-")]
    [InlineData(".")]
    [InlineData(",")]
    [InlineData("abc")]
    [InlineData("999999999999")]
    public void OptionalInt_InvalidInputFollowedByBlur_RevertsToEmptyAndClearsError(string invalidText)
    {
        int? boundValue = null;
        var cut = Render<SpokesNumericField<int?>>(p => p
            .Add(x => x.Label, "Max Uses")
            .Add(x => x.Min, 1)
            .Add(x => x.Clearable, true)
            .Add(x => x.Placeholder, "Any")
            .Add(x => x.Value, boundValue)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, v => boundValue = v)));

        cut.Find("input").Change(invalidText);
        Assert.True(cut.Instance.ConversionError);

        cut.Find("input").Blur();

        Assert.Null(boundValue);
        Assert.False(cut.Instance.ConversionError);
        Assert.False(cut.Instance.HasErrors);
        Assert.Empty(cut.Instance.ValidationErrors);
        Assert.True(string.IsNullOrEmpty(cut.Find("input").GetAttribute("value")));
    }

    [Fact]
    public void OptionalInt_WithPriorValidValue_InvalidInputThenBlur_RestoresPriorValueAndBoundBinding()
    {
        int? boundValue = 10;
        var cut = Render<SpokesNumericField<int?>>(p => p
            .Add(x => x.Label, "Max Uses")
            .Add(x => x.Min, 1)
            .Add(x => x.Value, boundValue)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, v => boundValue = v)));

        cut.Find("input").Change("abc");
        Assert.True(cut.Instance.ConversionError);

        cut.Find("input").Blur();

        Assert.Equal(10, boundValue);
        Assert.Equal("10", cut.Find("input").GetAttribute("value"));
        Assert.False(cut.Instance.ConversionError);
        Assert.False(cut.Instance.HasErrors);
        Assert.Empty(cut.Instance.ValidationErrors);
    }

    [Fact]
    public async Task OptionalInt_SpinButtonsAfterInvalidInput_ClearConversionError()
    {
        int? boundValue = null;
        var cut = Render<SpokesNumericField<int?>>(p => p
            .Add(x => x.Label, "Max Uses")
            .Add(x => x.Min, 1)
            .Add(x => x.Value, boundValue)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, v => boundValue = v)));

        cut.Find("input").Change("abc");
        Assert.True(cut.Instance.ConversionError);

        await cut.InvokeAsync(() => cut.Instance.Increment());

        Assert.Equal(1, boundValue);
        Assert.Equal("1", cut.Find("input").GetAttribute("value"));
        Assert.False(cut.Instance.ConversionError);
        Assert.False(cut.Instance.HasErrors);
        Assert.Empty(cut.Instance.ValidationErrors);
    }

    [Fact]
    public void OptionalInt_ParentSetsNewValueAfterInvalidInput_ClearsConversionError()
    {
        int? boundValue = 5;
        var cut = Render<SpokesNumericField<int?>>(p => p
            .Add(x => x.Label, "Max Uses")
            .Add(x => x.Min, 1)
            .Add(x => x.Value, boundValue)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, v => boundValue = v)));

        cut.Find("input").Change("abc");
        Assert.True(cut.Instance.ConversionError);

        boundValue = 20;
        cut.Render(p => p.Add(x => x.Value, boundValue));

        Assert.Equal("20", cut.Find("input").GetAttribute("value"));
        Assert.False(cut.Instance.ConversionError);
        Assert.False(cut.Instance.HasErrors);
        Assert.Empty(cut.Instance.ValidationErrors);
    }

    [Fact]
    public void OptionalInt_BlurAndParentResetToNull_ClearsStateCleanly()
    {
        int? boundValue = 5;
        var cut = Render<SpokesNumericField<int?>>(p => p
            .Add(x => x.Label, "Max Uses")
            .Add(x => x.Min, 1)
            .Add(x => x.Value, boundValue)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, v => boundValue = v)));

        cut.Find("input").Change("abc");
        cut.Find("input").Blur();
        Assert.Equal(5, boundValue);
        Assert.False(cut.Instance.ConversionError);

        boundValue = null;
        cut.Render(p => p.Add(x => x.Value, boundValue));

        Assert.True(string.IsNullOrEmpty(cut.Find("input").GetAttribute("value")));
        Assert.False(cut.Instance.ConversionError);
        Assert.False(cut.Instance.HasErrors);
        Assert.Empty(cut.Instance.ValidationErrors);
    }

    [Fact]
    public void RequiredDecimal_InvalidInputThenBlur_ClearsConversionErrorButPreservesRequiredError()
    {
        decimal? boundValue = null;
        var cut = Render<SpokesNumericField<decimal?>>(p => p
            .Add(x => x.Label, "Credit Limit")
            .Add(x => x.Required, true)
            .Add(x => x.RequiredError, "Credit Limit is required")
            .Add(x => x.Value, boundValue)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<decimal?>(this, v => boundValue = v)));

        cut.Find("input").Change("abc");
        cut.Find("input").Blur();

        Assert.Null(boundValue);
        Assert.False(cut.Instance.ConversionError);
        Assert.True(cut.Instance.HasErrors);
        Assert.Contains("Credit Limit is required", cut.Instance.ValidationErrors);
        Assert.DoesNotContain("Not a valid number", cut.Instance.ValidationErrors);
    }

    [Fact]
    public void NonNullableInt_InvalidInputThenBlur_RestoresLastValidValueInsteadOfClampingToMin()
    {
        int boundValue = 8080;
        var cut = Render<SpokesNumericField<int>>(p => p
            .Add(x => x.Label, "Port")
            .Add(x => x.Min, 1)
            .Add(x => x.Max, 65535)
            .Add(x => x.Value, boundValue)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int>(this, v => boundValue = v)));

        cut.Find("input").Change("abc");
        cut.Find("input").Blur();

        Assert.Equal(8080, boundValue);
        Assert.Equal("8080", cut.Find("input").GetAttribute("value"));
        Assert.False(cut.Instance.ConversionError);
        Assert.False(cut.Instance.HasErrors);
    }

    [Theory]
    [InlineData(1, "[0-9]*")]
    [InlineData(0, "[0-9]*")]
    [InlineData(-10, "[0-9\\-]*")]
    [InlineData(null, "[0-9\\-]*")]
    public void IntegerField_DerivesTightDefaultPatternFromMin(int? min, string expectedPattern)
    {
        var cut = Render<SpokesNumericField<int?>>(p =>
        {
            p.Add(x => x.Label, "Count");
            if (min.HasValue)
            {
                p.Add(x => x.Min, min.Value);
            }
        });

        Assert.Equal(expectedPattern, cut.Instance.Pattern);
    }

    [Fact]
    public void DecimalFieldAndExplicitPattern_RespectCallerConfiguration()
    {
        var decimalCut = Render<SpokesNumericField<decimal?>>(p => p
            .Add(x => x.Label, "Amount")
            .Add(x => x.Min, 0m)
            .Add(x => x.Format, "N2"));

        Assert.Null(decimalCut.Instance.Pattern);

        var explicitPatternCut = Render<SpokesNumericField<int?>>(p => p
            .Add(x => x.Label, "Custom")
            .Add(x => x.Min, 1)
            .Add(x => x.Pattern, "[0-9,]*"));

        Assert.Equal("[0-9,]*", explicitPatternCut.Instance.Pattern);
    }

    [Fact]
    public void RealBindValueParent_OptionalInt_InvalidInputThenBlur_RestoresPriorValueDespiteEchoRender()
    {
        var cut = Render<BindValueTestHost<int?>>(p => p
            .Add(x => x.InitialValue, 10)
            .Add(x => x.Min, 1));

        var field = cut.FindComponent<SpokesNumericField<int?>>();
        field.Find("input").Change("abc");
        // Parent re-rendered with echo value (null) during Change; ConversionError must stay active until blur
        Assert.True(field.Instance.ConversionError);

        field.Find("input").Blur();

        Assert.Equal(10, cut.Instance.CurrentValue);
        Assert.Equal("10", field.Find("input").GetAttribute("value"));
        Assert.False(field.Instance.ConversionError);
        Assert.False(field.Instance.HasErrors);
    }

    [Fact]
    public void RealBindValueParent_NonNullableInt_InvalidInputThenBlur_RestoresPriorValueInsteadOfMin()
    {
        var cut = Render<BindValueTestHost<int>>(p => p
            .Add(x => x.InitialValue, 500)
            .Add(x => x.Min, 10));

        var field = cut.FindComponent<SpokesNumericField<int>>();
        field.Find("input").Change("abc");
        Assert.True(field.Instance.ConversionError);

        field.Find("input").Blur();

        Assert.Equal(500, cut.Instance.CurrentValue);
        Assert.Equal("500", field.Find("input").GetAttribute("value"));
        Assert.False(field.Instance.ConversionError);
        Assert.False(field.Instance.HasErrors);
    }

    private sealed class BindValueTestHost<T> : ComponentBase
    {
        [Parameter] public T? InitialValue { get; set; }
        [Parameter] public T? Min { get; set; }
        public T? CurrentValue { get; private set; }

        protected override void OnInitialized() => CurrentValue = InitialValue;

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenComponent<SpokesNumericField<T>>(0);
            builder.AddAttribute(1, nameof(SpokesNumericField<T>.Label), "Bound Field");
            if (Min is not null)
            {
                builder.AddAttribute(2, nameof(SpokesNumericField<T>.Min), Min);
            }
            builder.AddAttribute(3, nameof(SpokesNumericField<T>.Value), CurrentValue);
            builder.AddAttribute(4, nameof(SpokesNumericField<T>.ValueChanged),
                EventCallback.Factory.Create<T?>(this, v =>
                {
                    CurrentValue = v;
                    StateHasChanged();
                }));
            builder.CloseComponent();
        }
    }
}
