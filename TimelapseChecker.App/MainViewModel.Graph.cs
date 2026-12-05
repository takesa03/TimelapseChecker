using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.Painting.Effects;
using SkiaSharp;
using TimelapseChecker.Core;

namespace TimelapseChecker.App;

/// <summary>
/// 指標の推移グラフ。判定履歴の全件を、撮影日時を横軸にして描く（別の日にフォルダを開いても、撮影した時刻どおりに出る）。
/// 範囲は 30分／1時間／3時間／全体。点をクリックすると、その画像を右に表示して履歴でも選ぶ。
/// </summary>
public partial class MainViewModel
{
    /// <summary>監視中で、最新の画像がこれより新しければ、横軸の右端を今の時刻にする（画像が止まると空白で分かる）。</summary>
    private static readonly TimeSpan LiveWindow = TimeSpan.FromMinutes(10);

    /// <summary>点の丸を描く上限（これより多いと線だけにする）。</summary>
    private const int MaxMarkers = 300;

    private static readonly SKColor SelectedColor = new(0xFF, 0xB7, 0x4D);

    // グラフの点 → 履歴の項目（点のクリックで、その画像を選ぶため）
    private readonly Dictionary<object, ResultItem> graphItems = new(ReferenceEqualityComparer.Instance);
    private DispatcherTimer? graphTimer;

    /// <summary>幅が狭い配信用レイアウトのときtrue。横軸の罫線・ラベルを間引く。</summary>
    public bool CompactGraph
    {
        get => compactGraph;
        set
        {
            if (compactGraph == value) return;
            compactGraph = value;
            RefreshGraph();
        }
    }
    private bool compactGraph;

    /// <summary>グラフの表示範囲（"30m"・"1h"・"3h"・"all"）。</summary>
    public string GraphRange
    {
        get => Settings.GraphRange is "30m" or "1h" or "3h" or "all" ? Settings.GraphRange : "30m";
        set
        {
            if (GraphRange == value) return;
            Settings.GraphRange = value;
            OnPropertyChanged();
            SaveSettings();
            RefreshGraph();
        }
    }

    [RelayCommand]
    private void SetGraphRange(string range) => GraphRange = range;

    [ObservableProperty]
    private ISeries[] areaSeries = Array.Empty<ISeries>();

    [ObservableProperty]
    private Axis[] areaXAxes = Array.Empty<Axis>();

    [ObservableProperty]
    private Axis[] areaYAxes = Array.Empty<Axis>();

    [ObservableProperty]
    private ISeries[] shiftSeries = Array.Empty<ISeries>();

    [ObservableProperty]
    private Axis[] shiftXAxes = Array.Empty<Axis>();

    [ObservableProperty]
    private Axis[] shiftYAxes = Array.Empty<Axis>();

    // 軸ごとに毎回新しいインスタンスを生成する（LiveChartsのPaintは共有できないため）
    private static SolidColorPaint NewAxisLabelPaint() => new(new SKColor(0xDC, 0xDC, 0xDC));
    private static SolidColorPaint NewAxisSeparatorPaint() => new(new SKColor(0x3F, 0x3F, 0x46));

    private static readonly SKColor LineColor = new(0x37, 0x8A, 0xDD);
    private static readonly SKColor CautionColor = new(0xED, 0xA1, 0x00);
    private static readonly SKColor WarningColor = new(0xE3, 0x49, 0x48);

    private void InitializeGraph()
    {
        // 監視中は横軸の右端が「今」になるため、画像が届かない間も定期的に更新する
        graphTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        graphTimer.Tick += (_, _) =>
        {
            if (IsMonitoring) RefreshGraph();
        };
        graphTimer.Start();
    }

    /// <summary>グラフの点がクリックされたとき（MainWindow から呼ぶ）。その画像を右に表示し、履歴でも選ぶ。</summary>
    /// <param name="dataSources">クリック位置に近い点（閾値線の点も含む）。履歴の点だけを使う。</param>
    public void SelectGraphPoint(IEnumerable<object?> dataSources)
    {
        foreach (var d in dataSources)
        {
            if (d != null && graphItems.TryGetValue(d, out var item))
            {
                SelectedHistory = item;
                return;
            }
        }
    }

    /// <summary>ウィンドウが実サイズを持ってから呼ぶ（初期化時にゼロサイズのまま描画されるのを避ける）。</summary>
    public void RefreshGraph()
    {
        if (loadingHistory) return;
        try
        {
            RefreshGraphCore();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"RefreshGraph 例外: {ex.Message}");
        }
    }

    private (DateTime From, DateTime To) GraphWindow(ResultItem[] items)
    {
        var now = DateTime.Now;
        if (items.Length == 0) return (now - SpanOf("30m"), now);

        var first = items[0].Time;
        var last = items[^1].Time;
        if (GraphRange == "all")
        {
            var span = last - first;
            if (span < TimeSpan.FromMinutes(10)) span = TimeSpan.FromMinutes(10);
            var pad = TimeSpan.FromTicks(span.Ticks / 50);
            var end = IsMonitoring && now - last < LiveWindow && now > last ? now : last + pad;
            return (first - pad, end);
        }

        var width = SpanOf(GraphRange);
        // 右端: 監視中で画像が届いているなら今の時刻、撮影後の確認なら最新の画像の撮影日時
        var to = IsMonitoring && now - last < LiveWindow && now > last ? now : last + TimeSpan.FromTicks(width.Ticks / 30);
        // 選んだ画像が範囲の外（または端のすぐ近く）なら、その画像を中心にする。
        // ただし撮影の最初より前・通常の右端より後ろには広げない（データの無い空白を出さず、切り替えで表示が跳ばないように）
        var margin = TimeSpan.FromTicks(width.Ticks / 20);
        if (SelectedHistory is { } sel && (sel.Time < to - width + margin || sel.Time > to - margin))
        {
            var latest = to;
            to = sel.Time + TimeSpan.FromTicks(width.Ticks / 2);
            var earliest = first - margin + width;
            if (to < earliest) to = earliest;
            if (to > latest) to = latest;
        }
        return (to - width, to);
    }

    /// <summary>線を切る間隔。撮影間隔（中央値）の5倍、ただし10分以上。</summary>
    private static TimeSpan GapThreshold(ResultItem[] sorted)
    {
        if (sorted.Length < 3) return TimeSpan.FromMinutes(10);
        var d = new List<long>(sorted.Length - 1);
        for (int i = 1; i < sorted.Length; i++) d.Add((sorted[i].Time - sorted[i - 1].Time).Ticks);
        d.Sort();
        var median = TimeSpan.FromTicks(d[d.Count / 2]);
        var t = TimeSpan.FromTicks(median.Ticks * 5);
        return t < TimeSpan.FromMinutes(10) ? TimeSpan.FromMinutes(10) : t;
    }

    private static TimeSpan SpanOf(string range) => range switch
    {
        "1h" => TimeSpan.FromHours(1),
        "3h" => TimeSpan.FromHours(3),
        _ => TimeSpan.FromMinutes(30),
    };

    private void RefreshGraphCore()
    {
        var all = History.OrderBy(i => i.Time).ToArray();
        var (from, to) = GraphWindow(all);

        // 範囲内の点（線が端まで届くよう、外側の1点ずつも含める）
        int lo = 0, hi = all.Length - 1;
        while (lo < all.Length && all[lo].Time < from) lo++;
        while (hi >= 0 && all[hi].Time > to) hi--;
        lo = Math.Max(0, lo - 1);
        hi = Math.Min(all.Length - 1, hi + 1);
        var pts = hi >= lo ? all[lo..(hi + 1)] : Array.Empty<ResultItem>();
        var visible = pts.Where(p => p.Time >= from && p.Time <= to).ToArray();
        bool markers = visible.Length <= MaxMarkers;

        graphItems.Clear();
        // 撮影の間隔が大きく空いた所（撮影の中断・別の日）は、線をつながない
        var gap = GapThreshold(all);
        DateTimePoint[] ToPoints(Func<ResultItem, double> value)
        {
            var list = new List<DateTimePoint>(pts.Length + 8);
            for (int i = 0; i < pts.Length; i++)
            {
                if (i > 0 && pts[i].Time - pts[i - 1].Time > gap)
                    list.Add(new DateTimePoint(pts[i - 1].Time + TimeSpan.FromTicks((pts[i].Time - pts[i - 1].Time).Ticks / 2), null));
                var dp = new DateTimePoint(pts[i].Time, value(pts[i]));
                graphItems[dp] = pts[i];
                list.Add(dp);
            }
            return list.ToArray();
        }

        var th = Settings.Thresholds;
        // 縦の範囲は表示中の値に合わせる（小さな変化も見えるように）。閾値を越えた値があれば、その閾値線も入れる
        var (areaMin, areaMax) = YRange(visible.Select(p => p.Area).ToArray(), AreaMinSpan, 1.0,
            low: true, th.AreaCaution, th.AreaWarning);
        var (shiftMin, shiftMax) = YRange(visible.Select(p => p.Shift).ToArray(), ShiftMinSpan, 0.0,
            low: false, th.ShiftCaution, th.ShiftWarning);

        var selected = SelectedHistory is { } s && s.Time >= from && s.Time <= to ? s : null;
        AreaSeries = BuildSeries(ToPoints(p => p.Area), from, to, th.AreaCaution, th.AreaWarning, markers, selected?.Time, areaMin, areaMax);
        ShiftSeries = BuildSeries(ToPoints(p => p.Shift), from, to, th.ShiftCaution, th.ShiftWarning, markers, selected?.Time, shiftMin, shiftMax);

        var step = SeparatorStep(to - from, CompactGraph ? 3 : 6);
        var separators = ComputeSeparators(from, to, step);
        // 日付をまたぐ範囲では、ラベルに日付も出す
        string format = from.Date != to.Date ? "M/d HH:mm" : "HH:mm";

        Axis MakeTimeAxis() => new()
        {
            Labeler = value => new DateTime((long)value).ToString(format),
            LabelsRotation = 0,
            MinLimit = from.Ticks,
            MaxLimit = to.Ticks,
            CustomSeparators = separators,
            LabelsPaint = NewAxisLabelPaint(),
            SeparatorsPaint = NewAxisSeparatorPaint(),
            // 既定の文字サイズ(16)だとグラフからはみ出すため小さくする
            TextSize = AxisTextSize,
        };

        AreaXAxes = new[] { MakeTimeAxis() };
        ShiftXAxes = new[] { MakeTimeAxis() };

        AreaYAxes = new[]
        {
            new Axis
            {
                Name = "面積比",
                NamePaint = NewAxisLabelPaint(),
                LabelsPaint = NewAxisLabelPaint(),
                SeparatorsPaint = NewAxisSeparatorPaint(),
                TextSize = AxisTextSize,
                NameTextSize = AxisNameTextSize,
                MinLimit = areaMin,
                MaxLimit = areaMax,
            },
        };

        ShiftYAxes = new[]
        {
            new Axis
            {
                Name = "ずれ(半径比)",
                NamePaint = NewAxisLabelPaint(),
                LabelsPaint = NewAxisLabelPaint(),
                SeparatorsPaint = NewAxisSeparatorPaint(),
                TextSize = AxisTextSize,
                NameTextSize = AxisNameTextSize,
                MinLimit = shiftMin,
                MaxLimit = shiftMax,
            },
        };
    }

    /// <summary>罫線の間隔。範囲に罫線が maxCount 本以下になる、キリの良い間隔を選ぶ。</summary>
    private static TimeSpan SeparatorStep(TimeSpan span, int maxCount)
    {
        int[] minutes = { 1, 2, 5, 10, 15, 30, 60, 120, 180, 360, 720, 1440 };
        foreach (var m in minutes)
        {
            if (span.TotalMinutes / m <= maxCount) return TimeSpan.FromMinutes(m);
        }
        return TimeSpan.FromDays(Math.Ceiling(span.TotalDays / maxCount));
    }

    /// <summary>実測値の折れ線と、注意(破線)・警告(点線)の閾値線を作る。</summary>
    private static ISeries[] BuildSeries(DateTimePoint[] values, DateTime from, DateTime to, double caution, double warning,
        bool markers, DateTime? selected, double yMin, double yMax)
    {
        LineSeries<DateTimePoint> Threshold(double y, SKColor color, float[] dash) => new()
        {
            Values = new[] { new DateTimePoint(from, y), new DateTimePoint(to, y) },
            Stroke = new SolidColorPaint(color, 1.5f) { PathEffect = new DashEffect(dash) },
            Fill = null,
            GeometrySize = 0,
            GeometryFill = null,
            GeometryStroke = null,
        };

        var series = new ISeries[]
        {
            new LineSeries<DateTimePoint>
            {
                Values = values,
                Stroke = new SolidColorPaint(LineColor, 2),
                Fill = null,
                LineSmoothness = 0,
                GeometrySize = markers ? 5 : 0,
                GeometryFill = markers ? new SolidColorPaint(LineColor.WithAlpha(200)) : null,
                GeometryStroke = null,
            },
            Threshold(caution, CautionColor, new float[] { 6, 4 }),
            Threshold(warning, WarningColor, new float[] { 2, 3 }),
        };
        if (selected is not { } t) return series;

        // 履歴で選んだ画像の位置（オレンジの縦線）
        var marker = new LineSeries<DateTimePoint>
        {
            Values = new[] { new DateTimePoint(t, yMin), new DateTimePoint(t, yMax) },
            Stroke = new SolidColorPaint(SelectedColor, 2),
            Fill = null,
            GeometrySize = 0,
            GeometryFill = null,
            GeometryStroke = null,
            IsHoverable = false,
        };
        return series.Append(marker).ToArray();
    }

    /// <summary>縦の範囲の最小の幅（揺れが小さいときに拡大しすぎないため）。</summary>
    private const double AreaMinSpan = 0.06;
    private const double ShiftMinSpan = 0.04;

    /// <summary>
    /// 表示中の値の最小〜最大に、上下に幅の 10% の余白を足した縦の範囲。幅は minSpan 以上（center を基準に広げる）。
    /// 閾値を越えた値（low=true なら閾値より小さい値）があれば、その閾値線も範囲に入れる。ずれは負にならない。
    /// </summary>
    private static (double Min, double Max) YRange(double[] values, double minSpan, double center, bool low, double caution, double warning)
    {
        if (values.Length == 0) return low ? (center - minSpan / 2, center + minSpan / 2) : (0, minSpan);
        double min = values.Min(), max = values.Max();
        foreach (var th in new[] { caution, warning })
        {
            if (low ? min < th : max > th) { min = Math.Min(min, th); max = Math.Max(max, th); }
        }
        double pad = (max - min) * 0.1;
        min -= pad;
        max += pad;
        if (max - min < minSpan)
        {
            double mid = low ? (min + max) / 2 : min;
            if (low) { min = mid - minSpan / 2; max = mid + minSpan / 2; }
            else max = min + minSpan;
        }
        if (!low) min = Math.Max(0, min);
        if (!low && max - min < minSpan) max = min + minSpan;
        return (min, max);
    }

    private double AxisTextSize =>CompactGraph ? 10 : 11;
    private double AxisNameTextSize => CompactGraph ? 10 : 12;

    private static List<double> ComputeSeparators(DateTime from, DateTime to, TimeSpan step)
    {
        var list = new List<double>();
        var midnight = to.Date;
        double index = Math.Floor((from - midnight).Ticks / (double)step.Ticks);
        var cursor = midnight + TimeSpan.FromTicks((long)(index * step.Ticks));
        while (cursor <= to)
        {
            if (cursor >= from) list.Add(cursor.Ticks);
            cursor += step;
        }
        return list;
    }
}






