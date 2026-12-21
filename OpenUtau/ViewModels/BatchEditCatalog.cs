// 取自 vocoder712/OpenUtauMobile dev @ 1397206507a88f3c3deda0219156df6e75a1458d
// OpenUtauMobile/ViewModels/BatchEditCatalog.cs，保留四项音符操作，图标和本地化沿用桌面宿主。
using System;
using System.Collections.Generic;
using System.Globalization;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.ViewModels;

internal enum BatchEditParameterKind
{
    None,
    Text,
    Integer,
    Decimal,
}

internal static class BatchEditUiConstants
{
    public const int DefaultTransposeSemitones = 1;
    public const string DefaultTailLyric = "R";
    public const string DefaultBreathLyric = "br";
}

internal sealed class BatchEditDescriptor
{
    public required string Id { get; init; }
    public required string TitleKey { get; init; }
    public BatchEditParameterKind ParameterKind { get; init; }
    public string ParameterLabelKey { get; init; } = string.Empty;
    public Func<UProject, string> DefaultValueFactory { get; init; } = _ => string.Empty;
    public double? Minimum { get; init; }
    public double? Maximum { get; init; }
    public required Func<string, BatchEdit> Factory { get; init; }

    public bool TryCreate(string? parameterValue, out BatchEdit? operation, out string validationMessage)
    {
        string value = (parameterValue ?? string.Empty).Trim();
        string? errorKey = ParameterKind switch
        {
            BatchEditParameterKind.Text when string.IsNullOrWhiteSpace(value) => "BatchEdit.Validation.Required",
            BatchEditParameterKind.Integer when !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int integer) ||
                !IsWithinRange(integer) => "BatchEdit.Validation.Number",
            BatchEditParameterKind.Decimal when !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ||
                !double.IsFinite(number) || !IsWithinRange(number) => "BatchEdit.Validation.Number",
            _ => null,
        };
        validationMessage = errorKey == null ? string.Empty : ThemeManager.GetString(errorKey);
        operation = errorKey == null ? Factory(value) : null;
        return operation != null;
    }

    private bool IsWithinRange(double value) =>
        (!Minimum.HasValue || value >= Minimum.Value) && (!Maximum.HasValue || value <= Maximum.Value);
}

internal static class BatchEditCatalog
{
    public static IReadOnlyList<BatchEditDescriptor> Items { get; } =
    [
        TextParameter("add-tail-note",
            "BatchEdit.Action.AddTailNote", "BatchEdit.Parameter.Lyric",
            BatchEditUiConstants.DefaultTailLyric,
            value => new AddTailNote(value, "BatchEdit.Action.AddTailNote")),
        TextParameter("remove-tail-note",
            "BatchEdit.Action.RemoveTailNote", "BatchEdit.Parameter.Lyric",
            BatchEditUiConstants.DefaultTailLyric,
            value => new RemoveTailNote(value, "BatchEdit.Action.RemoveTailNote")),
        TextParameter("add-breath-note",
            "BatchEdit.Action.AddBreathNote", "BatchEdit.Parameter.Lyric",
            BatchEditUiConstants.DefaultBreathLyric,
            value => new AddBreathNote(value)),
        IntegerParameter("transpose",
            "BatchEdit.Action.Transpose", "BatchEdit.Parameter.Semitones",
            BatchEditUiConstants.DefaultTransposeSemitones,
            null, null, value => new Transpose(value, "BatchEdit.Action.Transpose")),
    ];

    private static BatchEditDescriptor TextParameter(
        string id,
        string titleKey,
        string parameterLabelKey,
        string defaultValue,
        Func<string, BatchEdit> factory)
    {
        return new BatchEditDescriptor
        {
            Id = id,
            TitleKey = titleKey,
            ParameterKind = BatchEditParameterKind.Text,
            ParameterLabelKey = parameterLabelKey,
            DefaultValueFactory = _ => defaultValue,
            Factory = factory,
        };
    }

    private static BatchEditDescriptor IntegerParameter(
        string id,
        string titleKey,
        string parameterLabelKey,
        int defaultValue,
        double? minimum,
        double? maximum,
        Func<int, BatchEdit> factory)
    {
        return new BatchEditDescriptor
        {
            Id = id,
            TitleKey = titleKey,
            ParameterKind = BatchEditParameterKind.Integer,
            ParameterLabelKey = parameterLabelKey,
            DefaultValueFactory = _ => defaultValue.ToString(CultureInfo.InvariantCulture),
            Minimum = minimum,
            Maximum = maximum,
            Factory = value => factory(int.Parse(value, CultureInfo.InvariantCulture)),
        };
    }
}
