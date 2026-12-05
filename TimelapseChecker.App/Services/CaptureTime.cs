using System;
using System.IO;
using System.Text.RegularExpressions;

namespace TimelapseChecker.App.Services;

/// <summary>
/// 画像の撮影日時を求める。SharpCap のタイムラプス出力（例: "Timelapse of Sun_00023 10_46_59.tif"）は
/// ファイル名に撮影の時刻だけが入り、TIFF に日時のタグが無いため、
/// 時刻はファイル名から取る。日付は、フォルダのパスに日付（SharpCap の既定は "2026-10-11" のフォルダ）があればそれを、
/// 無ければファイルの更新日時から取る（ファイルをコピーすると更新日時が変わることがあるため、フォルダの日付を優先する）。
/// ファイル名に時刻が無ければ更新日時を使う。
/// </summary>
public static class CaptureTime
{
    /// <summary>既定のファイル名の時刻パターン（名前付きグループ h・m・s）。</summary>
    public const string DefaultPattern = @"(?<h>\d{1,2})_(?<m>\d{2})_(?<s>\d{2})";

    private static readonly Regex FolderDate = new(@"(?<!\d)(?<y>20\d{2})-(?<mo>\d{2})-(?<d>\d{2})(?!\d)", RegexOptions.CultureInvariant);

    private static string cachedPattern = "";
    private static Regex? cachedRegex;

    public static DateTime Get(string path, string? pattern)
    {
        DateTime written;
        try
        {
            written = File.GetLastWriteTime(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return DateTime.Now;
        }
        // ファイルが無いとき、GetLastWriteTime は 1601 年を返す
        if (written.Year < 1980) written = DateTime.Now;

        var regex = RegexFor(string.IsNullOrWhiteSpace(pattern) ? DefaultPattern : pattern);
        if (regex == null) return written;

        // 時刻は、ファイル名の最後に現れるものを使う（連番の数字と取り違えないため）
        Match? last = null;
        foreach (Match m in regex.Matches(Path.GetFileNameWithoutExtension(path))) last = m;
        if (last == null
            || !int.TryParse(last.Groups["h"].Value, out int h) || h > 23
            || !int.TryParse(last.Groups["m"].Value, out int mi) || mi > 59
            || !int.TryParse(last.Groups["s"].Value, out int s) || s > 59)
        {
            return written;
        }

        var time = new TimeSpan(h, mi, s);
        if (DateFromFolder(path) is { } day) return day + time;

        var t = written.Date + time;
        // 日付をまたいだ場合（撮影は 23:59、書き込みは 0:00 など）は、更新日時に近い方の日にする
        if (t - written > TimeSpan.FromHours(12)) t = t.AddDays(-1);
        else if (written - t > TimeSpan.FromHours(12)) t = t.AddDays(1);
        return t;
    }

    /// <summary>画像のあるフォルダ（から上）のパスの、いちばん内側の日付。</summary>
    private static DateTime? DateFromFolder(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
        Match? last = null;
        foreach (Match m in FolderDate.Matches(dir)) last = m;
        if (last == null) return null;
        try
        {
            return new DateTime(int.Parse(last.Groups["y"].Value), int.Parse(last.Groups["mo"].Value), int.Parse(last.Groups["d"].Value));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static Regex? RegexFor(string pattern)
    {
        lock (typeof(CaptureTime))
        {
            if (pattern != cachedPattern)
            {
                cachedPattern = pattern;
                try
                {
                    cachedRegex = new Regex(pattern, RegexOptions.CultureInvariant);
                }
                catch (ArgumentException)
                {
                    cachedRegex = null;   // 設定のパターンが壊れていたら、更新日時だけを使う
                }
            }
            return cachedRegex;
        }
    }
}
