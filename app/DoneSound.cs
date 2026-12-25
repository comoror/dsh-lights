using System.IO;

namespace DshLights;

internal sealed record DoneSoundOption(string Id, string FileName);

/// <summary>
/// The finished cue is user-selectable. Waiting and error deliberately keep
/// their fixed Windows cues, so "finished" and "needs you" stay distinguishable.
/// </summary>
internal static class DoneSound
{
    public const string DefaultId = "default";
    public const string CustomId = "custom";

    public static readonly DoneSoundOption[] Ringtones =
    [
        new("ring01", "Ring01.wav"),
        new("ring02", "Ring02.wav"),
        new("ring03", "Ring03.wav"),
        new("ring04", "Ring04.wav"),
        new("ring05", "Ring05.wav"),
        new("ring06", "Ring06.wav"),
        new("ring07", "Ring07.wav"),
        new("ring08", "Ring08.wav"),
        new("ring09", "Ring09.wav"),
        new("ring10", "Ring10.wav"),
    ];

    public static readonly DoneSoundOption[] Cues =
    [
        new("chimes", "chimes.wav"),
        new("notify", "notify.wav"),
        new("ding", "ding.wav"),
    ];

    public static string StateDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dsh-lights");

    public static string StateFile => Path.Combine(StateDir, "done-sound.txt");

    public static string MediaDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");

    public static bool IsPreset(string id) => Find(id) is not null;

    public static DoneSoundOption? Find(string id) =>
        Ringtones.FirstOrDefault(option => option.Id == id)
        ?? Cues.FirstOrDefault(option => option.Id == id);

    public static string Label(string id) => id switch
    {
        "chimes" => Strings.SoundChimes,
        "notify" => Strings.SoundNotify,
        "ding" => Strings.SoundDing,
        _ => Find(id) is { } option ? Path.GetFileNameWithoutExtension(option.FileName) : id,
    };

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
