using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenRevelare.Core;

namespace OpenRevelare.Gui.Services;

/// <summary>A detached key covering every writable parameter, including curves, matrices and
/// dust edits. Large LCC buffers are immutable loaded snapshots, so identity replaces a pixel hash.</summary>
internal static class PreviewParametersKey
{
    private static readonly PropertyInfo[] Properties = typeof(FrameParams).GetProperties()
        .Where(p => p.CanRead && p.CanWrite).OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
    // Exclude only known downstream controls. New parameters conservatively invalidate film
    // preparation until their stage is reviewed; never infer scope from UI grouping.
    private static readonly HashSet<string> DownstreamProperties = new(StringComparer.Ordinal)
    {
        nameof(FrameParams.WbGains), nameof(FrameParams.ExposureEv), nameof(FrameParams.BlackPoint),
        nameof(FrameParams.WhitePoint), nameof(FrameParams.Contrast), nameof(FrameParams.Highlights),
        nameof(FrameParams.Shadows), nameof(FrameParams.Saturation), nameof(FrameParams.Hsl), nameof(FrameParams.CurvePointsM),
        nameof(FrameParams.BypassedFinishingModules),
        nameof(FrameParams.CurvePointsR), nameof(FrameParams.CurvePointsG), nameof(FrameParams.CurvePointsB),
        nameof(FrameParams.CurvePreserveHue), nameof(FrameParams.CurveHasEndpoints),
        nameof(FrameParams.OutputIntent), nameof(FrameParams.OutputSpace), nameof(FrameParams.HdrPeakNits),
        nameof(FrameParams.PrintLut), nameof(FrameParams.PrintLutOutput), nameof(FrameParams.DisplayReferredStage2),
    };
    private static readonly HashSet<string> AfterNegativePreparation = new(DownstreamProperties, StringComparer.Ordinal)
    {
        nameof(FrameParams.TBase), nameof(FrameParams.DMinPerChannel), nameof(FrameParams.DMaxPerChannel),
        nameof(FrameParams.ChromaChannelScale), nameof(FrameParams.DecoupleChromaMatrix),
        nameof(FrameParams.DecoupleChromaAmp), nameof(FrameParams.UseC41Crosstalk),
        nameof(FrameParams.CropRect), nameof(FrameParams.Rotation), nameof(FrameParams.QuarterTurns),
        nameof(FrameParams.FlipH), nameof(FrameParams.FlipV),
    };
    private static readonly HashSet<string> FromCurves = new(StringComparer.Ordinal)
    {
        nameof(FrameParams.CurvePointsM), nameof(FrameParams.CurvePointsR), nameof(FrameParams.CurvePointsG),
        nameof(FrameParams.CurvePointsB), nameof(FrameParams.CurvePreserveHue), nameof(FrameParams.CurveHasEndpoints),
        nameof(FrameParams.Saturation), nameof(FrameParams.Hsl),
    };
    private static readonly JsonSerializerOptions Options = new()
    {
        IncludeFields = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new MatrixConverter(), new FieldConverter(), new NumberConverter() },
    };
    private sealed record Identity(long Value);
    private static long _nextIdentity;
    private static readonly ConditionalWeakTable<ImageBuffer, Identity> Fields = new();

    internal static string Create(FrameParams parameters) => Create(parameters, excluded: null);
    internal static string CreateFilm(FrameParams parameters) => Create(parameters, DownstreamProperties);

    internal static string CreateNegative(FrameParams parameters) => Create(parameters, AfterNegativePreparation);
    private static readonly HashSet<string> MixerOnly = [nameof(FrameParams.Hsl)];
    internal static string CreateBeforeMixer(FrameParams parameters) => Create(parameters, MixerOnly, FinishingModule.Hsl);

    internal static string CreateBeforeCurves(FrameParams parameters) => Create(parameters, FromCurves,
        FinishingModule.Curves | FinishingModule.Saturation | FinishingModule.Hsl);

    private static string Create(FrameParams parameters, HashSet<string>? excluded, FinishingModule ignoredModules = FinishingModule.None)
    {
        var key = new StringBuilder();
        foreach (var property in Properties)
        {
            if (excluded?.Contains(property.Name) == true) continue;
            key.Append(property.Name).Append(':');
            object? value = property.Name == nameof(FrameParams.BypassedFinishingModules)
                ? parameters.BypassedFinishingModules & ~ignoredModules : property.GetValue(parameters);
            key.Append(JsonSerializer.Serialize(value, property.PropertyType, Options));
            key.Append(';');
        }
        return key.ToString();
    }

    private sealed class MatrixConverter : JsonConverter<double[,]>
    {
        public override double[,] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, double[,] value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(value.GetLength(0)); writer.WriteNumberValue(value.GetLength(1));
            foreach (double cell in value) JsonSerializer.Serialize(writer, cell, options);
            writer.WriteEndArray();
        }
    }

    private sealed class NumberConverter : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
        {
            // Slider round trips legitimately produce -0, whose rendered meaning is identical.
            if (double.IsFinite(value)) writer.WriteNumberValue(value == 0 ? 0 : value);
            else writer.WriteStringValue(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private sealed class FieldConverter : JsonConverter<ImageBuffer>
    {
        public override ImageBuffer Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, ImageBuffer value, JsonSerializerOptions options)
            => writer.WriteNumberValue(Fields.GetValue(value, _ => new(Interlocked.Increment(ref _nextIdentity))).Value);
    }
}
