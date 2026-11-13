using System.Globalization;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Game.Host;
using Meitou.Modding;
using Meitou.Simulation;

namespace Meitou.Brutality;

/// <summary>Shows the lead's Brutality level in the stats window's Combat column, and its description when selected.</summary>
internal sealed class StockStatsRow
{
    const string Stat = "brutality";
    static StockStatsRow? installed;
    readonly FieldInfo player, selectedStat, session;
    readonly PropertyInfo scale;
    readonly MethodInfo selected;

    StockStatsRow(Type window, Type ui)
    {
        player = AccessTools.GetDeclaredFields(window).Single(field => field.FieldType == ui);
        selectedStat = StockHostParts.Field(window, "SelectedStat");
        session = AccessTools.GetDeclaredFields(ui).Single(field => field.FieldType == typeof(WorldSession));
        scale = StockHostParts.Property(ui, "UiScale");
        selected = AccessTools.Method(ui, "Selected", Type.EmptyTypes) ?? throw new MissingMethodException(ui.FullName, "Selected");
    }

    internal static void Install(ModContext context)
    {
        try
        {
            var ui = AccessTools.TypeByName("Meitou.Game.PlayerInterface") ?? throw new TypeLoadException("PlayerInterface");
            var window = AccessTools.TypeByName("Meitou.Game.Ui.StatsWindow") ?? throw new TypeLoadException("StatsWindow");
            var content = AccessTools.Method(window, "AddStatsContent", [typeof(List<UiControl>)])
                ?? throw new MissingMethodException(window.FullName, "AddStatsContent");
            var description = AccessTools.Method(window, "AddStatDescription", [typeof(List<UiControl>)])
                ?? throw new MissingMethodException(window.FullName, "AddStatDescription");
            installed = new(window, ui);
            context.Harmony.Patch(content, postfix: new HarmonyMethod(typeof(StockStatsRow), nameof(ContentPostfix)));
            context.Harmony.Patch(description, prefix: new HarmonyMethod(typeof(StockStatsRow), nameof(DescriptionPrefix)));
        }
        catch (Exception error)
        {
            installed = null;
            context.Log($"Brutality stats row unavailable: {error.GetBaseException().Message}");
        }
    }

    static void ContentPostfix(object __instance, List<UiControl> controls) => installed?.AddRow(__instance, controls);

    static bool DescriptionPrefix(object __instance, List<UiControl> controls) =>
        installed is not { } row || row.selectedStat.GetValue(__instance) as string != Stat || !row.AddDescription(__instance, controls);

    /// <summary>The row goes after Martial arts, before the Ranged heading; the rows below it move down one.</summary>
    void AddRow(object window, List<UiControl> controls)
    {
        if (controls.FirstOrDefault(c => c.Name == "Skills2Panel") is not { } panel) return;
        var ui = player.GetValue(window)!;
        float factor = Scale(ui), height = 20 * factor;
        var heading = controls.FirstOrDefault(c => c.Name == "Skills2Panel-heading-4");
        float y = heading?.Bounds.Y + 2 * factor ?? panel.Bounds.Y + 5 * height;
        for (int i = 0; i < controls.Count; i++)
        {
            var control = controls[i];
            if (control.Name.StartsWith("Skills2Panel-", StringComparison.Ordinal) && control.Bounds.Y >= y - 2 * factor)
                controls[i] = control with { Bounds = control.Bounds with { Y = control.Bounds.Y + height } };
        }

        var clip = panel.Bounds.Intersect(panel.Clip ?? panel.Bounds);
        var text = new Dictionary<string, string> { ["FontName"] = "Kenshi_StandardFont_Medium", ["TextAlign"] = "Left VCenter" };
        // The same ink as the stock skill rows (Martial arts is the row above).
        if (controls.FirstOrDefault(c => c.Name == "Skills2Panel-label-3")?.Properties.GetValueOrDefault("TextColour") is { } ink)
            text["TextColour"] = ink;
        string level = MathF.Floor(Progress(ui).Level).ToString("0", CultureInfo.InvariantCulture);
        var label = new UiRect(panel.Bounds.X, y, Math.Max(0, panel.Bounds.Width - 36 * factor), height);
        var value = new UiRect(panel.Bounds.X + panel.Bounds.Width - 32 * factor, y, 32 * factor, height);
        controls.Add(new("brutality-stat-label", "Button", label, "Brutality", "stat:" + Stat, "", true, text, Vector4.Zero, Pickable: true, Clip: clip));
        controls.Add(new("brutality-stat-value", "Button", value, level, "stat:" + Stat, "", true,
            new Dictionary<string, string>(text) { ["TextAlign"] = "Right VCenter" }, Vector4.Zero, Pickable: true, Clip: clip));
    }

    /// <summary>The help lines, the next-level bar and the cleave chance, in the stock description panels.</summary>
    bool AddDescription(object window, List<UiControl> controls)
    {
        if (controls.FirstOrDefault(c => c.Name == "Description1Panel") is not { } left
            || controls.FirstOrDefault(c => c.Name == "Description2Panel") is not { } right) return false;
        var ui = player.GetValue(window)!;
        float factor = Scale(ui), row = Math.Min(20 * factor, Math.Max(8, (left.Bounds.Height - 4 * factor) / 9));
        var progress = Progress(ui);
        AddHelp(controls, left, factor, row);

        var bar = new UiRect(right.Bounds.X + 17 * factor, right.Bounds.Y + 8 * factor, Math.Max(0, right.Bounds.Width - 30 * factor), 12 * factor);
        var none = new Dictionary<string, string>();
        controls.Add(new("brutality-progress-empty", "Widget", bar, "", "", "Kenshi_ProgressBarEmptySkin", true, none, Vector4.Zero, Pickable: false));
        if (progress.Progress01 > 0)
            controls.Add(new("brutality-progress-fill", "Widget", bar with { Width = bar.Width * progress.Progress01 }, "", "",
                "Kenshi_ProgressBarFilledSkin", true, none, Vector4.Zero, Pickable: false));
        string next = progress.Level >= BrutalityProgress.MaximumLevel
            ? "Mastered" : string.Create(CultureInfo.InvariantCulture, $"Next level: {progress.Progress01:P0}");
        Text(controls, "brutality-progress-caption", new(bar.X, bar.Y - 4 * factor, bar.Width, row), next, right.Bounds, factor);

        string chance = BrutalityPolicy.BisectionChance(progress.Level).ToString("P0", CultureInfo.InvariantCulture);
        string body = "Experience in brutal melee combat teaches precise finishing cuts.\n\nBody cleaves require a lethal, powerful slash to the "
            + "chest or stomach after armour. The weapon and attack direction must allow it.\n\nCurrent cleave chance on eligible hits: "
            + chance + ".\nAt level 100: 95%.";
        var area = new UiRect(bar.X, bar.Y + 28 * factor, bar.Width, Math.Max(0, right.Bounds.Height - 38 * factor));
        Text(controls, "brutality-description", area, body, right.Bounds, factor);
        return true;
    }

    static void AddHelp(List<UiControl> controls, UiControl left, float factor, float row)
    {
        string[] lines =
        [
            "Brutality", "Combat effects", "20: Scalp wounds", "40: Major head wounds, decapitation", "60: Body cleaves",
            "Training", "Fight capable enemies in melee", "Stronger opponents improve experience", "Helpless targets grant no experience",
        ];
        for (int i = 0; i < lines.Length; i++)
        {
            var bounds = new UiRect(left.Bounds.X + 16 * factor, left.Bounds.Y + 4 * factor + row * i, left.Bounds.Width - 24 * factor, row);
            Text(controls, $"brutality-help-{i}", bounds, lines[i], left.Bounds, factor, i == 0 ? 18 : 14);
        }
    }

    static void Text(List<UiControl> controls, string name, UiRect bounds, string caption, UiRect clip, float factor, int pixels = 14)
    {
        var properties = new Dictionary<string, string>
        {
            ["FontPixels"] = Math.Max(8, (int)MathF.Round(pixels * factor)).ToString(CultureInfo.InvariantCulture),
            ["TextColour"] = "0.48 0.40 0.32", ["TextAlign"] = "Left Top", ["WordWrap"] = "true",
        };
        controls.Add(new(name, "TextBox", bounds, caption, "", "", true, properties, Vector4.Zero, Pickable: false, Clip: clip));
    }

    float Scale(object ui) => scale.GetValue(ui) is float factor && factor > 0 ? factor : 1;

    /// <summary>The first selected character's published progression, as the Brutality panel reads it.</summary>
    BrutalityProgress Progress(object ui)
    {
        float experience = 0;
        if (session.GetValue(ui) is WorldSession shown && selected.Invoke(ui, null) is IReadOnlyList<CharacterSnapshot> { Count: > 0 } chosen
            && StockProgression.For(shown.World) is { } progression)
            progression.TryExperience(chosen[0].Id, out experience);
        return new(experience);
    }
}
