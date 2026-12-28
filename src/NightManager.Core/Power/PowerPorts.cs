using System.Globalization;
using System.Text.RegularExpressions;
using NightManager.Core.Contracts;

namespace NightManager.Core.Power;

/// <summary>
/// Power boxes as NINA sees them (any Switch device: Pegasus, Digital Loggers through its ASCOM/Alpaca driver…):
/// what kind each switch is, the unit a reading is in, how finely its value is worth sending, and which ports
/// probably feed something that mustn't lose power mid-night.
/// </summary>
public static class PowerPorts {
    /// <summary>An on/off port (0/1).</summary>
    public const string Boolean = "boolean";
    /// <summary>A port with a range (a dew heater's PWM, an adjustable output).</summary>
    public const string Variable = "variable";
    /// <summary>A read-only switch: input voltage, current, power, temperature, humidity…</summary>
    public const string Gauge = "gauge";

    public static string Kind(bool writable, double? min, double? max, double? step) {
        if (!writable) return Gauge;
        var lo = min ?? 0;
        var hi = max ?? 1;
        // 0..1 in one step (or a driver that says nothing about its range) is a plain on/off port.
        return hi - lo <= 1 && (step is null || step >= hi - lo) ? Boolean : Variable;
    }

    /// <summary>The unit a switch's name suggests ("Input Voltage" → V, "Dew A %" → %), or null.</summary>
    public static string? Unit(string name) {
        var n = name.ToLowerInvariant();
        if (Has(n, @"\bah\b|amp ?hours?")) return "Ah";
        if (Has(n, @"\bwh\b|watt ?hours?")) return "Wh";
        if (Has(n, @"\(v\)|\bvolt|voltage|\bvin\b|\[v\]")) return "V";
        if (Has(n, @"\(a\)|\bamp|current|\[a\]")) return "A";
        if (Has(n, @"\(w\)|\bwatt|\bpower draw|\bwattage|\[w\]|^\s*(total |output |input )?power\s*$")) return "W";
        if (Has(n, @"temp|°c|\(c\)|\bdeg")) return "°C";
        if (Has(n, @"humid|\brh\b")) return "%";
        if (Has(n, @"dew ?point")) return "°C";
        if (Has(n, @"%|percent|\bpwm\b|\bdew\b|duty")) return "%";
        return null;
    }

    /// <summary>A reading rounded to what's worth showing (and storing): 12.3 V, 2.45 A, 31 W, 64 %.</summary>
    public static double? RoundGauge(double? value, string? unit) {
        if (value is not double v || !double.IsFinite(v)) return null;
        return unit switch {
            "V" or "°C" or "W" => Math.Round(v, 1),
            "A" or "Ah" => Math.Round(v, 2),
            "%" or "Wh" => Math.Round(v),
            _ => Significant(v, 3)
        };
    }

    /// <summary>
    /// How much a reading must move before the stored state is rewritten (the live lane still has exact values):
    /// a box's voltage and current wobble all the time and would otherwise rewrite the record every few seconds.
    /// </summary>
    public static double SignatureStep(string? unit, double value) => unit switch {
        "V" => 0.2,
        "A" => 0.25,
        "W" => 5,
        "°C" => 0.5,
        "%" => 5,
        "Ah" => 0.5,
        "Wh" => 10,
        _ => Math.Max(Math.Abs(value) * 0.05, 1e-6)
    };

    /// <summary>A variable port's value is quantized to 5 % of its range for the signature (auto dew control moves it).</summary>
    public static double VariableStep(double? min, double? max) => Math.Max(((max ?? 100) - (min ?? 0)) * 0.05, 1e-6);

    /// <summary>The switch as the snapshot carries it: kind, unit, a rounded reading and a warning for ports that matter.</summary>
    public static SwitchItem Describe(int index, string name, double? value, bool writable, double? min = null, double? max = null, double? step = null) {
        var kind = Kind(writable, min, max, step);
        var unit = kind == Gauge ? Unit(name) : kind == Variable ? "%" : null;
        // A variable port is a percentage only when its range says so (0..100); otherwise it's just a number.
        if (kind == Variable && ((min ?? 0) != 0 || max != 100)) unit = null;
        return new SwitchItem {
            Index = index, Name = name, Writable = writable, Min = min, Max = max, Step = step,
            Value = kind == Gauge ? RoundGauge(value, unit) : value,
            Kind = kind, Unit = unit,
            Caution = writable ? CycleWarning(name) : null,
        };
    }

    /// <summary>
    /// What cutting this port's power may break, from its name, or null when nothing stands out. The app shows it in
    /// the slide-to-confirm sheet before a power-cycle or switching it off.
    /// </summary>
    public static string? CycleWarning(string name) {
        var n = " " + name.ToLowerInvariant().Replace('_', ' ').Replace('-', ' ') + " ";
        // Dew heaters and their kin are harmless to cycle, whatever else the name says ("Dew scope").
        if (Has(n, @"\bdew\b|\bheater\b|\bheat\b|\bfan\b|\blight\b|\bflat\b")) return null;
        if (Has(n, @"\bmount\b|\beq\d|\bcem\d|\bam[35]\b|\bheq\d|\beqmod\b|\bgem\b|\bonstep\b|\bpier\b|\btelescope\b|\bscope\b"))
            return "This port may power the mount: cycling it mid-night loses tracking and the mount may need homing or a fresh plate-solve.";
        if (Has(n, @"\bpc\b|\bcomputer\b|\bnuc\b|\bmini ?pc\b|\blaptop\b|\busb\b|\bhub\b|\bstellarmate\b|\basiair\b|\bpi\b|\braspberry\b"))
            return "This port may power the PC or a USB hub: cycling it can drop every device on it and NINA's connection to them.";
        if (Has(n, @"\bmain\b|\bmains\b|\bmaster\b|\ball\b|\binput\b|\bsupply\b|\bpsu\b|\bpower in\b"))
            return "This may be the main power: cycling it can switch off everything behind it.";
        if (Has(n, @"\bcamera\b|\bcam\b|\bccd\b|\bcmos\b|\bimager\b|\bimaging\b|\basi ?\d|\bqhy|\bzwo\b|\batik\b|\bmoravian\b|\bsbig\b|\bpoa\b"))
            return "This port may power a camera: cycling it stops any exposure and the cooler, which then needs to cool again.";
        return null;
    }

    private static bool Has(string text, string pattern) => Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant);

    private static double Significant(double v, int digits) {
        if (v == 0) return 0;
        var scale = Math.Pow(10, digits - (int)Math.Floor(Math.Log10(Math.Abs(v))) - 1);
        return Math.Round(v * scale) / scale;
    }

    internal static string Format(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
