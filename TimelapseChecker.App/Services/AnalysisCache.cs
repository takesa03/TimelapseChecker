using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TimelapseChecker.Core;

namespace TimelapseChecker.App.Services;

/// <summary>
/// 画像の解析結果（面積・重心・明るさなどの特徴量）を、ファイルごとに保存しておく（AstroPhotoChecker と同じ方式）。
/// 監視を始め直したとき、ファイルが変わっていなければ画像を読み直さずにこれを使う（判定は今の基準でやり直す）。
/// 保存先は exe の横の settings/cache/analysis（撮影フォルダには書かない）。
/// ファイルの大きさ・更新時刻・名前、または解析の条件（<see cref="FormatVersion"/>）が変わっていれば使わない。
/// </summary>
public sealed class AnalysisCache
{
    /// <summary>解析の中身（FrameAnalyzer）を変えたら上げる（古いキャッシュを使わないため）。</summary>
    public const int FormatVersion = 1;

    /// <summary>解析用の縮小幅（FrameAnalyzer.Analyze の既定値）。変えたら保存済みの解析は使わない。</summary>
    public const int AnalysisWidth = 580;

    private static readonly JsonSerializerOptions Json = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly string dir;
    private readonly string signature;

    public AnalysisCache(string directory)
    {
        dir = directory;
        signature = $"{FormatVersion}:{AnalysisWidth}";
    }

    public static string RootDirectory => Path.Combine(AppPaths.SettingsDirectory, "cache", "analysis");

    /// <summary>監視フォルダごとのキャッシュの置き場所（フォルダのパスから作った名前で分ける）。</summary>
    public static string DirectoryFor(string watchFolder)
        => Path.Combine(RootDirectory, Hash(Path.GetFullPath(watchFolder).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant())[..16]);

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private string FileFor(string imagePath) => Path.Combine(dir, Hash(Path.GetFullPath(imagePath).ToUpperInvariant())[..24] + ".json");

    private sealed record Entry(string Signature, string FileName, long Size, long WriteTicksUtc, FrameMetrics Value);

    /// <summary>保存してある解析結果（ファイルが変わっていない場合だけ）。プレビュー画像は持たない。</summary>
    public FrameMetrics? TryLoad(string imagePath)
    {
        try
        {
            var f = FileFor(imagePath);
            if (!File.Exists(f)) return null;
            var info = new FileInfo(imagePath);
            if (!info.Exists) return null;
            var e = JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(f), Json);
            if (e == null || e.Signature != signature || e.Size != info.Length || e.WriteTicksUtc != info.LastWriteTimeUtc.Ticks
                || !string.Equals(e.FileName, info.Name, StringComparison.OrdinalIgnoreCase)) return null;
            return WithPath(e.Value, imagePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;   // 壊れていたら読み直すだけ
        }
    }

    /// <summary>解析結果を保存する（プレビュー画像は保存しない）。保存できなくても判定には影響しない。</summary>
    public void Save(FrameMetrics m)
    {
        try
        {
            var info = new FileInfo(m.FilePath);
            if (!info.Exists) return;
            Directory.CreateDirectory(dir);
            var f = FileFor(m.FilePath);
            var tmp = f + ".tmp";
            var entry = new Entry(signature, info.Name, info.Length, info.LastWriteTimeUtc.Ticks, WithPreviews(m, null, null));
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(entry, Json));
            File.Move(tmp, f, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 次回は読み直すだけ
        }
    }

    private static FrameMetrics WithPath(FrameMetrics m, string path) => Copy(m, path, m.PreviewJpeg, m.OriginalJpeg);

    /// <summary>プレビュー画像だけを差し替えた複製。</summary>
    public static FrameMetrics WithPreviews(FrameMetrics m, byte[]? gray, byte[]? original) => Copy(m, m.FilePath, gray, original);

    private static FrameMetrics Copy(FrameMetrics m, string path, byte[]? gray, byte[]? original) => new()
    {
        FilePath = path,
        Area = m.Area,
        CenterX = m.CenterX,
        CenterY = m.CenterY,
        Contrast = m.Contrast,
        Range = m.Range,
        BackgroundLevel = m.BackgroundLevel,
        TouchesEdge = m.TouchesEdge,
        EdgeArtifactStrength = m.EdgeArtifactStrength,
        EdgeArtifactRun = m.EdgeArtifactRun,
        EdgeArtifactSide = m.EdgeArtifactSide,
        Width = m.Width,
        Height = m.Height,
        DiskBrightness = m.DiskBrightness,
        Unevenness = m.Unevenness,
        PreviewJpeg = gray,
        OriginalJpeg = original,
    };
}
