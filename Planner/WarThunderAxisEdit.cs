using VisualControlsBinder.Games;

namespace VisualControlsBinder.Planner;

[Flags]
internal enum WarThunderAxisFields
{
    None = 0,
    Relative = 1 << 0,
    RelativeStep = 1 << 1,
    RelativeSensitivity = 1 << 2,
    Invert = 1 << 3,
    DeadZone = 1 << 4,
    Multiplier = 1 << 5,
    Nonlinearity = 1 << 6,
    Correction = 1 << 7,
    KeepValueWhenDisabled = 1 << 8,
    All = (1 << 9) - 1
}

internal sealed record WarThunderAxisEdit(string AxisId, bool ViaVJoy, WarThunderAxisSettings Values, WarThunderAxisFields Fields)
{
    internal bool IsValid() => !string.IsNullOrWhiteSpace(AxisId) &&
        Fields != WarThunderAxisFields.None && (Fields & ~WarThunderAxisFields.All) == 0 && Values is not null;

    internal WarThunderAxisSettings ApplyTo(WarThunderAxisSettings current) => current with
    {
        Relative = Use(WarThunderAxisFields.Relative) ? Values.Relative : current.Relative,
        RelativeStep = Use(WarThunderAxisFields.RelativeStep) ? Values.RelativeStep : current.RelativeStep,
        RelativeSensitivity = Use(WarThunderAxisFields.RelativeSensitivity) ? Values.RelativeSensitivity : current.RelativeSensitivity,
        Invert = Use(WarThunderAxisFields.Invert) ? Values.Invert : current.Invert,
        DeadZone = Use(WarThunderAxisFields.DeadZone) ? Values.DeadZone : current.DeadZone,
        Multiplier = Use(WarThunderAxisFields.Multiplier) ? Values.Multiplier : current.Multiplier,
        Nonlinearity = Use(WarThunderAxisFields.Nonlinearity) ? Values.Nonlinearity : current.Nonlinearity,
        Correction = Use(WarThunderAxisFields.Correction) ? Values.Correction : current.Correction,
        KeepValueWhenDisabled = Use(WarThunderAxisFields.KeepValueWhenDisabled)
            ? Values.KeepValueWhenDisabled : current.KeepValueWhenDisabled
    };

    private bool Use(WarThunderAxisFields field) => (Fields & field) != 0;

    internal static WarThunderAxisFields Changes(WarThunderAxisSettings before, WarThunderAxisSettings after)
    {
        WarThunderAxisFields fields = WarThunderAxisFields.None;
        if (before.Relative != after.Relative) fields |= WarThunderAxisFields.Relative;
        if (before.RelativeStep != after.RelativeStep) fields |= WarThunderAxisFields.RelativeStep;
        if (before.RelativeSensitivity != after.RelativeSensitivity) fields |= WarThunderAxisFields.RelativeSensitivity;
        if (before.Invert != after.Invert) fields |= WarThunderAxisFields.Invert;
        if (before.DeadZone != after.DeadZone) fields |= WarThunderAxisFields.DeadZone;
        if (before.Multiplier != after.Multiplier) fields |= WarThunderAxisFields.Multiplier;
        if (before.Nonlinearity != after.Nonlinearity) fields |= WarThunderAxisFields.Nonlinearity;
        if (before.Correction != after.Correction) fields |= WarThunderAxisFields.Correction;
        if (before.KeepValueWhenDisabled != after.KeepValueWhenDisabled) fields |= WarThunderAxisFields.KeepValueWhenDisabled;
        return fields;
    }
}
