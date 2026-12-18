using System.Globalization;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor;

namespace Spokes_Server.Components.Shared;

/// <summary>
/// Canonical numeric input primitive extending <see cref="MudNumericField{T}"/> to fix MudBlazor 9
/// conversion-error state bugs across Family and Business editions:
/// <list type="bullet">
///   <item>Normalizes whitespace-only input to empty and forces DOM text sync so nullable fields resolve cleanly to <c>null</c>.</item>
///   <item>Tightens default key-filter <see cref="MudNumericField{T}.Pattern"/> for integer types (<c>[0-9]*</c> when non-negative, <c>[0-9\-]*</c> when signed).</item>
///   <item>Self-heals on blur by restoring the last valid value (surviving intermediate <c>@bind-Value</c> echo re-renders) and clearing stale <c>"Not a valid number"</c> conversion errors while preserving real validation rules (<c>Required</c>, custom validators).</item>
///   <item>Clears stale conversion errors on spin-button (<c>Increment</c>/<c>Decrement</c>) and genuine parent programmatic value updates.</item>
/// </list>
/// </summary>
public class SpokesNumericField<T> : MudNumericField<T>
{
    private bool _hasLastValidValue;
    private T? _lastValidValue;
    private string? _appliedDefaultPattern;
    private bool _inUserTextUpdate;
    private bool _hasConversionErrorEcho;
    private T? _conversionErrorEchoValue;

    protected override void OnParametersSet()
    {
        base.OnParametersSet();

        if (!ConversionError)
        {
            _lastValidValue = ReadValue;
            _hasLastValidValue = true;
            _hasConversionErrorEcho = false;
        }

        ApplyDefaultIntegerPattern();
    }

    protected override async Task SetTextAndUpdateValueAsync(string? text, bool updateValue = true)
    {
        if (!ConversionError)
        {
            _lastValidValue = ReadValue;
            _hasLastValidValue = true;
            _hasConversionErrorEcho = false;
        }

        var isNonEmptyWhitespace = text is not null && text.Length > 0 && string.IsNullOrWhiteSpace(text);

        // Let MudBlazor record the raw whitespace text (so ReadText actually transitions away from ""
        // and OnBlurredAsync's restore forces Blazor to clear the browser's live <input>.value),
        // while treating whitespace-only input on nullable types as an intentional clear to null.
        if (isNonEmptyWhitespace && Nullable.GetUnderlyingType(typeof(T)) is not null)
        {
            _lastValidValue = default;
            _hasLastValidValue = true;
        }

        _inUserTextUpdate = true;
        try
        {
            await base.SetTextAndUpdateValueAsync(text, updateValue);
        }
        finally
        {
            _inUserTextUpdate = false;
        }

        if (ConversionError)
        {
            // Remember the fallback value MudBlazor just emitted via ValueChanged (e.g., null for int?
            // or clamped Min for non-nullable int) so the immediate @bind-Value parent echo re-render
            // does not clear ConversionError or overwrite _lastValidValue before OnBlurredAsync runs.
            _hasConversionErrorEcho = true;
            _conversionErrorEchoValue = ReadValue;
        }
        else
        {
            _lastValidValue = ReadValue;
            _hasLastValidValue = true;
            _hasConversionErrorEcho = false;
        }
    }

    protected override async Task SetValueAndUpdateTextAsync(T? value, bool updateText = true, bool force = false)
    {
        var shouldClearConversionError = !_inUserTextUpdate && updateText && ConversionError;
        if (shouldClearConversionError)
        {
            _hasConversionErrorEcho = false;
            ResetConverterErrors();
        }

        await base.SetValueAndUpdateTextAsync(value, updateText, force);

        if (shouldClearConversionError)
        {
            _lastValidValue = ReadValue;
            _hasLastValidValue = true;
            await ValidateAsync();
        }
        else if (!_inUserTextUpdate && !ConversionError)
        {
            _lastValidValue = ReadValue;
            _hasLastValidValue = true;
            _hasConversionErrorEcho = false;
        }
    }

    protected override async Task UpdateTextPropertyAsync(bool updateValue)
    {
        if (!_inUserTextUpdate && !updateValue && ConversionError)
        {
            // Ignore the immediate @bind-Value echo of the conversion-error fallback value so the
            // user's invalid text stays untouched until blur or an explicit value change.
            if (_hasConversionErrorEcho && EqualityComparer<T?>.Default.Equals(ReadValue, _conversionErrorEchoValue))
            {
                return;
            }

            _hasConversionErrorEcho = false;
            ResetConverterErrors();
            await base.UpdateTextPropertyAsync(updateValue);
            _lastValidValue = ReadValue;
            _hasLastValidValue = true;
            await ValidateAsync();
            return;
        }

        await base.UpdateTextPropertyAsync(updateValue);
    }

    protected override async Task OnBlurredAsync(FocusEventArgs obj)
    {
        if (ConversionError)
        {
            _hasConversionErrorEcho = false;
            ResetConverterErrors();
            var restoreValue = _hasLastValidValue ? _lastValidValue : ReadValue;
            await base.SetValueAndUpdateTextAsync(restoreValue, updateText: true, force: true);
            await base.OnBlurredAsync(obj);
            await ValidateAsync();
            return;
        }

        await base.OnBlurredAsync(obj);
    }

    private void ApplyDefaultIntegerPattern()
    {
        var isUsingDefaultOrUnset = string.IsNullOrEmpty(Pattern)
            || (_appliedDefaultPattern is not null && string.Equals(Pattern, _appliedDefaultPattern, StringComparison.Ordinal));

        if (!isUsingDefaultOrUnset)
        {
            _appliedDefaultPattern = null;
            return;
        }

        var underlying = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (!string.IsNullOrEmpty(GetFormat()) || !IsIntegerType(underlying))
        {
            if (_appliedDefaultPattern is not null && string.Equals(Pattern, _appliedDefaultPattern, StringComparison.Ordinal))
            {
                Pattern = null;
            }
            _appliedDefaultPattern = null;
            return;
        }

        var defaultPattern = IsNonNegativeOnly(underlying) ? "[0-9]*" : "[0-9\\-]*";
        Pattern = defaultPattern;
        _appliedDefaultPattern = defaultPattern;
    }

    private static bool IsIntegerType(Type type) =>
        type == typeof(int)
        || type == typeof(long)
        || type == typeof(short)
        || type == typeof(sbyte)
        || type == typeof(byte)
        || type == typeof(ushort)
        || type == typeof(uint)
        || type == typeof(ulong);

    private bool IsNonNegativeOnly(Type underlying)
    {
        if (underlying == typeof(byte)
            || underlying == typeof(ushort)
            || underlying == typeof(uint)
            || underlying == typeof(ulong))
        {
            return true;
        }

        object? minObj = Min;
        if (minObj is null)
        {
            return false;
        }

        try
        {
            return Convert.ToDecimal(minObj, CultureInfo.InvariantCulture) >= 0m;
        }
        catch
        {
            return false;
        }
    }
}
