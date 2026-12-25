using System.IO;

namespace DshLights;

internal sealed record DoneSoundOption(string Id, string FileName, double Seconds);

/// <summary>
/// The finished cue is user-selectable. Waiting and error deliberately keep
/// their fixed Windows cues, so "finished" and "needs you" stay distinguishable.
/// </summary>
internal static class DoneSound
{
    public const string DefaultId = "default";
    public const string CustomId = "custom";
    public const string DefaultShortCueId = "ding";

    // Kept deliberately short: these are notification cues, not phone calls.
    // Seconds is the measured duration of the Windows WAV and is shown in the menu.
    public static readonly DoneSoundOption[] ShortCues =
    [
        new("menu-command", "Windows Menu Command.wav", 0.15),
        new("ding", "ding.wav", 0.40),
        new("default-short", "Windows Default.wav", 0.41),
        new("chord", "chord.wav", 0.65),
        new("restore", "Windows Restore.wav", 0.88),
        new("balloon", "Windows Balloon.wav", 1.01),
        new("chimes", "chimes.wav", 1.23),
        new("notify", "notify.wav", 1.29),
        new("notify-system", "Windows Notify System Generic.wav", 1.29),
    ];

    public static string StateDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dsh-lights");

    public static string StateFile => Path.Combine(StateDir, "done-sound.txt");

    public static string MediaDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");

    public static bool IsPreset(string id) => Find(id) is not null;

    public static DoneSoundOption? Find(string id) =>
        ShortCues.FirstOrDefault(option => option.Id == id);

    public static string Label(string id) => id switch
    {
        "menu-command" => Strings.SoundMenuCommand,
        "chimes" => Strings.SoundChimes,
        "notify" => Strings.SoundNotify,
        "ding" => Strings.SoundDing,
        "default-short" => Strings.SoundDefaultShort,
        "chord" => Strings.SoundChord,
        "restore" => Strings.SoundRestore,
        "balloon" => Strings.SoundBalloon,
        "notify-system" => Strings.SoundNotifySystem,
        _ => Find(id) is { } option
            ? $"{Path.GetFileNameWithoutExtension(option.FileName)}（{option.Seconds:0.0}s）"
            : id,
    };

    private static bool IsLegacyRingtone(string id) =>
        id.Length == 6
        && id.StartsWith("ring", StringComparison.OrdinalIgnoreCase)
        && id[4..].All(char.IsAsciiDigit);

    public static (string Id, string? CustomPath) Load()
    {
        try
        {
            if (!File.Exists(StateFile)) return (DefaultId, null);
            var text = File.ReadAllText(StateFile).Trim();
            if (text.Length == 0) return (DefaultId, null);

            const string customPrefix = "custom|";
            if (text.StartsWith(customPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var path = text[customPrefix.Length..].Trim();
                if (path.Length > 0 && File.Exists(path)) return (CustomId, path);
                return (DefaultId, null);
            }

            if (IsPreset(text)) return (text, null);

            // Windows Ring01-Ring10 ran for 3.5-13 seconds. Migrate anyone who
            // chose one to the shortest ordinary cue instead of silently
            // falling back to tada.
            if (IsLegacyRingtone(text))
            {
                Save(DefaultShortCueId, null);
                return (DefaultShortCueId, null);
            }
        }
        catch
        {
            // A bad preference file must not stop the strip from starting.
        }
        return (DefaultId, null);
    }

    public static void Save(string id, string? customPath)
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            var value = id == CustomId && !string.IsNullOrWhiteSpace(customPath)
                ? $"custom|{customPath}"
                : id;
            File.WriteAllText(StateFile, value);
        }
        catch
        {
            // A read-only profile just forgets the preference.
        }
    }

    /// <summary>The file to play, or null when the selection no longer exists.</summary>
    public static string? ResolvePath(string id, string? customPath)
    {
        var path = id switch
        {
            CustomId => customPath,
            DefaultId => Path.Combine(MediaDir, "tada.wav"),
            _ => Find(id) is { } option ? Path.Combine(MediaDir, option.FileName) : null,
        };
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;
    }
}
