using System;
using System.Collections.Generic;
using System.Linq;
using PreySense.Frontend.Services;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// How long the laptop stays awake while the Predator-key black screen is up. By default Windows' own timers
/// apply, and on a Modern Standby laptop the screen turning off for idleness sends it to standby; here the user can
/// keep it (and the black screen) awake for up to an hour, after which Windows' timers apply again.
/// </summary>
public partial class MainViewModel
{
    /// <summary>The choices offered, in minutes (0 = Windows decides).</summary>
    public static readonly int[] BlackScreenKeepAwakeChoices = { 0, 5, 10, 15, 30, 45, 60 };

    /// <summary>The saved choice, rounded to an offered one (a hand-edited file may hold any value up to 60).</summary>
    public int BlackScreenKeepAwakeMinutes
    {
        get
        {
            try { return Math.Clamp(TuningStore.GetCurrent().General.BlackScreenKeepAwakeMinutes, 0, 60); }
            catch { return 0; }
        }
    }

    /// <summary>The choices as shown in Settings.</summary>
    public IReadOnlyList<string> BlackScreenKeepAwakeChoiceNames =>
        BlackScreenKeepAwakeChoices
            .Select(m => m == 0 ? LocalizationService.Get("Windows_Decides") : LocalizationService.Format("Black_Screen_Minutes", m))
            .ToArray();

    public int BlackScreenKeepAwakeIndex
    {
        get => BlackScreenChoiceIndex(BlackScreenKeepAwakeMinutes);
        set
        {
            if (value < 0 || value >= BlackScreenKeepAwakeChoices.Length || value == BlackScreenKeepAwakeIndex) return;
            int minutes = BlackScreenKeepAwakeChoices[value];
            try { TuningStore.Update(cfg => cfg.General.BlackScreenKeepAwakeMinutes = minutes); }
            catch (Exception ex)
            {
                DiagnosticMessage = $"Could not save the black screen setting: {ex.Message}";
                return;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(BlackScreenKeepAwakeMinutes));
        }
    }

    /// <summary>The offered choice closest to a saved value (ties go to the shorter one).</summary>
    internal static int BlackScreenChoiceIndex(int minutes)
    {
        int best = 0;
        for (int i = 1; i < BlackScreenKeepAwakeChoices.Length; i++)
            if (Math.Abs(BlackScreenKeepAwakeChoices[i] - minutes) < Math.Abs(BlackScreenKeepAwakeChoices[best] - minutes))
                best = i;
        return best;
    }
}
