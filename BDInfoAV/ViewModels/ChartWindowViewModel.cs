//============================================================================
// BDInfo - Blu-ray Video and Audio Analysis Tool
// Copyright © 2010 Cinema Squid
//
// This library is free software; you can redistribute it and/or
// modify it under the terms of the GNU Lesser General Public
// License as published by the Free Software Foundation; either
// version 2.1 of the License, or (at your option) any later version.
//
// This library is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
// Lesser General Public License for more details.
//
// You should have received a copy of the GNU Lesser General Public
// License along with this library; if not, write to the Free Software
// Foundation, Inc., 59 Temple Place, Suite 330, Boston, MA  02111-1307  USA
//=============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using BDInfo.DataTypes;
using BDInfo.Views;
using BDInfoLib.BDROM;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Avalonia;
using OxyPlot.Legends;
using OxyPlot.Series;
using ReactiveUI;

namespace BDInfo.ViewModels;

public class ChartWindowViewModel : ViewModelBase
{
    private PlotModel _plotViewModel;
    private PlotController _plotController;
    private string _defaultFileName = string.Empty;
    internal string DefaultFileName => _defaultFileName;
    private string _windowTitle = "Chart";
    private string _statusText = string.Empty;
    private string _unitText = string.Empty;
    private bool _isTimeSeriesChart;
    private bool _isShowPointValues;
    private bool _canUnZoom;

    private readonly Stack<(double Min, double Max)> _zoomHistory = new();
    private (double Min, double Max) _currentXRange;
    private double _initialXMax;
    private AxisChangeTypes _lastChangeType = AxisChangeTypes.Reset;
    private DateTime _lastChangeTime = DateTime.MinValue;
    private bool _suppressAxisHistory;

    public PlotModel PlotViewModel
    {
        get => _plotViewModel;
        set => this.RaiseAndSetIfChanged(ref _plotViewModel, value);
    }

    public PlotController PlotController
    {
        get => _plotController;
        set => this.RaiseAndSetIfChanged(ref _plotController, value);
    }

    public string WindowTitle
    {
        get => _windowTitle;
        set => this.RaiseAndSetIfChanged(ref _windowTitle, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => this.RaiseAndSetIfChanged(ref _statusText, value);
    }

    public bool IsTimeSeriesChart
    {
        get => _isTimeSeriesChart;
        set => this.RaiseAndSetIfChanged(ref _isTimeSeriesChart, value);
    }

    public bool CanUnZoom
    {
        get => _canUnZoom;
        set => this.RaiseAndSetIfChanged(ref _canUnZoom, value);
    }

    public bool IsShowPointValues
    {
        get => _isShowPointValues;
        set
        {
            if (_isShowPointValues == value) return;
            this.RaiseAndSetIfChanged(ref _isShowPointValues, value);
            UpdatePlotController();
            if (!value)
            {
                PlotViewModel?.PlotView?.HideTracker();
            }
        }
    }

    public Size WindowSize => BDInfoSettings.WindowSize;

    public ChartWindowViewModel()
    {
        PlotController = CreateConfiguredController();
    }

    public ChartWindowViewModel(int chartType, TSPlaylistFile playlist, ushort pid, int angleIndex)
    {
        _defaultFileName = BDInfoSettings.UseImagePrefix
            ? BDInfoSettings.UseImagePrefixValue
            : $"{ToolBox.FixVolumeLabel(playlist.BDROM.VolumeLabel)}-{Path.GetFileNameWithoutExtension(playlist.Name)}-";

        switch (chartType)
        {
            case 0:
                GenerateWindowChart(playlist, pid, angleIndex, 1);
                _defaultFileName += "bitrate-01s";
                break;
            case 1:
                GenerateWindowChart(playlist, pid, angleIndex, 5);
                _defaultFileName += "bitrate-05s";
                break;
            case 2:
                GenerateWindowChart(playlist, pid, angleIndex, 10);
                _defaultFileName += "bitrate-10s";
                break;
            case 3:
                GenerateFrameSizeChart(playlist, pid, angleIndex);
                _defaultFileName += "frame-size";
                break;
            case 4:
                GenerateFrameTypeChart(playlist, pid, angleIndex, false);
                _defaultFileName += "frame-type-count";
                break;
            case 5:
                GenerateFrameTypeChart(playlist, pid, angleIndex, true);
                _defaultFileName += "frame-type-size";
                break;
        }

        WindowTitle = $"{playlist.Name}: {PlotViewModel?.Title}";
        PlotController = CreateConfiguredController();

        if (PlotViewModel != null)
        {
            ApplyTheme(PlotViewModel, IsDarkThemeActive(), forExport: false);
        }
    }

    public void RefreshTheme()
    {
        if (PlotViewModel == null) return;

        ApplyTheme(PlotViewModel, IsDarkThemeActive(), forExport: false);
        PlotViewModel.InvalidatePlot(false);
    }

    private static bool IsDarkThemeActive()
    {
        if (Application.Current?.ActualThemeVariant is { } variant)
            return variant == ThemeVariant.Dark;

        return BDInfoSettings.Theme == AppTheme.Dark;
    }

    private PlotController CreateConfiguredController()
    {
        var controller = new PlotController();

        // Reserve Right-click exclusively for opening the ContextMenu without conflict.
        controller.UnbindMouseDown(OxyMouseButton.Right);
        controller.UnbindMouseDown(OxyMouseButton.Right, OxyModifierKeys.Control);
        controller.UnbindMouseDown(OxyMouseButton.Right, OxyModifierKeys.Shift);
        controller.UnbindMouseEnter();

        if (IsTimeSeriesChart)
        {
            // Match BDInfoGUI: Left-drag box selection zooms horizontally; Shift+Left or Middle pans; Wheel zooms horizontally.
            controller.BindMouseDown(OxyMouseButton.Left, PlotCommands.ZoomRectangle);
            controller.BindMouseDown(OxyMouseButton.Left, OxyModifierKeys.Shift, PlotCommands.PanAt);
            controller.BindMouseDown(OxyMouseButton.Middle, PlotCommands.PanAt);
            controller.BindMouseDown(OxyMouseButton.Left, OxyModifierKeys.None, 2, PlotCommands.ResetAt);
            controller.BindMouseDown(OxyMouseButton.Left, OxyModifierKeys.Control, PlotCommands.SnapTrack);

            if (IsShowPointValues)
            {
                controller.BindMouseEnter(PlotCommands.HoverSnapTrack);
            }
        }
        else
        {
            // Disable zoom/pan on Frame Type bar & pie charts (matching FormChart.cs).
            controller.UnbindMouseDown(OxyMouseButton.Left);
            controller.UnbindMouseDown(OxyMouseButton.Middle);
            controller.UnbindMouseWheel();

            if (IsShowPointValues)
            {
                controller.BindMouseEnter(PlotCommands.HoverTrack);
            }
            else
            {
                controller.BindMouseDown(OxyMouseButton.Left, PlotCommands.Track);
            }
        }

        return controller;
    }

    private void UpdatePlotController()
    {
        PlotController = CreateConfiguredController();
    }

    private void AttachXAxisHistory(OxyPlot.Axes.Axis xAxis, double totalLength)
    {
        _initialXMax = Math.Max(1D, totalLength);
        _currentXRange = (0D, _initialXMax);
        _zoomHistory.Clear();
        CanUnZoom = false;

#pragma warning disable CS0618
        xAxis.AxisChanged += (_, e) =>
#pragma warning restore CS0618
        {
            if (_suppressAxisHistory) return;

            if (e.ChangeType == AxisChangeTypes.Reset)
            {
                _zoomHistory.Clear();
                _currentXRange = (0D, _initialXMax);
                _lastChangeType = AxisChangeTypes.Reset;
                _lastChangeTime = DateTime.MinValue;
                CanUnZoom = false;
                return;
            }

            var now = DateTime.UtcNow;
            if (e.ChangeType != _lastChangeType || (now - _lastChangeTime).TotalMilliseconds > 300)
            {
                _zoomHistory.Push(_currentXRange);
            }

            _currentXRange = (xAxis.ActualMinimum, xAxis.ActualMaximum);
            _lastChangeType = e.ChangeType;
            _lastChangeTime = now;
            CanUnZoom = _zoomHistory.Count > 0;
        };
    }

    public void UnZoom()
    {
        if (!IsTimeSeriesChart || PlotViewModel == null || _zoomHistory.Count == 0) return;

        var xAxis = PlotViewModel.DefaultXAxis;
        if (xAxis == null) return;

        var previous = _zoomHistory.Pop();
        _suppressAxisHistory = true;
        try
        {
            if (_zoomHistory.Count == 0)
            {
                PlotViewModel.ResetAllAxes();
                _currentXRange = (0D, _initialXMax);
            }
            else
            {
                xAxis.Zoom(previous.Min, previous.Max);
                _currentXRange = previous;
            }

            _lastChangeType = AxisChangeTypes.Reset;
            _lastChangeTime = DateTime.MinValue;
            PlotViewModel.InvalidatePlot(false);
        }
        finally
        {
            _suppressAxisHistory = false;
        }

        CanUnZoom = _zoomHistory.Count > 0;
    }

    public void UndoAllZoomPan()
    {
        SetScaleToDefault();
    }

    public void SetScaleToDefault()
    {
        if (!IsTimeSeriesChart || PlotViewModel == null) return;

        _suppressAxisHistory = true;
        try
        {
            _zoomHistory.Clear();
            PlotViewModel.ResetAllAxes();
            _currentXRange = (0D, _initialXMax);
            _lastChangeType = AxisChangeTypes.Reset;
            _lastChangeTime = DateTime.MinValue;
            PlotViewModel.InvalidatePlot(false);
        }
        finally
        {
            _suppressAxisHistory = false;
        }

        CanUnZoom = false;
    }

    public void UpdateHoverPosition(double screenX, double screenY)
    {
        if (!IsTimeSeriesChart || PlotViewModel == null || !PlotViewModel.PlotArea.Contains(screenX, screenY))
        {
            StatusText = string.Empty;
            return;
        }

        var xAxis = PlotViewModel.DefaultXAxis;
        var yAxis = PlotViewModel.DefaultYAxis;
        if (xAxis == null || yAxis == null)
        {
            StatusText = string.Empty;
            return;
        }

        var seconds = Math.Max(0D, xAxis.InverseTransform(screenX));
        var value = Math.Max(0D, yAxis.InverseTransform(screenY));
        var time = TimeSpan.FromSeconds(seconds);
        var formattedTime = $"{(int)time.TotalHours:D2}:{time.Minutes:D2}:{time.Seconds:D2}.{time.Milliseconds / 10:D2}";

        StatusText = $"Time: {seconds:F3} sec ({formattedTime})   Value: {value:F2} {_unitText}";
    }

    public void ClearHoverPosition()
    {
        StatusText = string.Empty;
    }

    private static void ApplyTheme(PlotModel model, bool darkTheme, bool forExport)
    {
        var textColor = darkTheme ? OxyColor.FromRgb(230, 230, 230) : OxyColors.Black;
        var borderColor = darkTheme ? OxyColor.FromRgb(115, 115, 115) : OxyColors.Black;
        var plotAreaBg = darkTheme
            ? OxyColor.FromRgb(24, 24, 24)
            : OxyColors.White;
        var modelBg = forExport
            ? OxyColors.White
            : (darkTheme ? OxyColors.Transparent : OxyColors.White);
        var tickColor = darkTheme ? OxyColor.FromRgb(145, 145, 145) : OxyColors.Black;
        var minorTickColor = darkTheme ? OxyColor.FromRgb(100, 100, 100) : OxyColor.FromRgb(90, 90, 90);
        var gridColor = darkTheme
            ? OxyColor.FromAColor(35, OxyColors.White)
            : OxyColor.FromAColor(28, OxyColors.Black);

        model.Background = modelBg;
        model.TextColor = textColor;
        model.TitleColor = textColor;
        model.SubtitleColor = textColor;

        var isPieChart = model.Series.OfType<OxyPlot.Series.PieSeries>().Any();
        model.PlotAreaBackground = isPieChart ? OxyColors.Transparent : plotAreaBg;
        model.PlotAreaBorderColor = isPieChart ? OxyColors.Transparent : borderColor;
        model.PlotAreaBorderThickness = isPieChart ? new OxyThickness(0) : new OxyThickness(1);

        foreach (var legend in model.Legends)
        {
            legend.LegendTextColor = textColor;
            legend.LegendTitleColor = textColor;
            legend.LegendBackground = darkTheme
                ? OxyColor.FromAColor(180, OxyColor.FromRgb(32, 32, 32))
                : OxyColors.Transparent;
            legend.LegendBorder = OxyColors.Transparent;
        }

        foreach (var axis in model.Axes)
        {
            axis.TextColor = textColor;
            axis.TitleColor = textColor;
            axis.TicklineColor = tickColor;
            axis.MinorTicklineColor = minorTickColor;
            axis.AxislineColor = borderColor;
            axis.MajorGridlineColor = gridColor;
        }

        foreach (var series in model.Series)
        {
            switch (series)
            {
                case OxyPlot.Series.AreaSeries areaSeries:
                    if (darkTheme)
                    {
                        areaSeries.Color = OxyColor.FromAColor(130, OxyColor.FromRgb(135, 155, 180));
                        areaSeries.Color2 = OxyColor.FromAColor(130, OxyColor.FromRgb(135, 155, 180));
                        areaSeries.Fill = OxyColor.FromAColor(75, OxyColor.FromRgb(135, 155, 180));
                    }
                    else
                    {
                        areaSeries.Color = OxyColor.FromAColor(160, OxyColors.LightGray);
                        areaSeries.Color2 = OxyColor.FromAColor(160, OxyColors.LightGray);
                        areaSeries.Fill = OxyColor.FromAColor(125, OxyColors.LightGray);
                    }
                    break;

                case OxyPlot.Series.LineSeries lineSeries:
                    lineSeries.Color = darkTheme
                        ? OxyColor.FromRgb(215, 215, 215)
                        : OxyColor.FromRgb(105, 105, 105);
                    break;

                case OxyPlot.Series.BarSeries barSeries:
                    barSeries.LabelColor = textColor;
                    if (barSeries.Title == "Average")
                    {
                        barSeries.FillColor = darkTheme
                            ? OxyColor.FromRgb(90, 155, 225)
                            : OxyColor.FromRgb(80, 80, 80);
                        barSeries.StrokeColor = borderColor;
                        barSeries.StrokeThickness = 1;
                    }
                    else
                    {
                        barSeries.FillColor = darkTheme
                            ? OxyColor.FromAColor(90, OxyColor.FromRgb(210, 210, 210))
                            : OxyColor.FromRgb(210, 210, 210);
                        barSeries.StrokeColor = borderColor;
                        barSeries.StrokeThickness = 1;
                    }
                    break;

                case OxyPlot.Series.PieSeries pieSeries:
                    pieSeries.Stroke = darkTheme ? OxyColor.FromRgb(30, 30, 30) : OxyColors.White;
                    pieSeries.StrokeThickness = 1.5;
                    break;
            }
        }
    }

    private void GenerateWindowChart(TSPlaylistFile playlist, ushort pid, int angleIndex, int windowSize)
    {
        IsTimeSeriesChart = true;
        _unitText = "Mbps";

        PlotViewModel = new PlotModel
        {
            Title = $"Video Bitrate: {windowSize}-Second Window",
            PlotType = PlotType.XY
        };

        List<PlotMeasurement> dataPoints = new();

        Queue<double> windowBits = new();
        Queue<double> windowSeconds = new();
        double windowBitsSum = 0;
        double windowSecondsSum = 0;

        var pointSeconds = 1D;
        var pointMin = double.MaxValue;
        var pointMax = 0D;
        var pointAvg = 0D;
        var pointCount = 0;

        foreach (var clip in playlist.StreamClips)
        {
            if (clip.AngleIndex != angleIndex ||
                clip.StreamFile?.StreamDiagnostics == null ||
                !clip.StreamFile.StreamDiagnostics.ContainsKey(pid))
            {
                continue;
            }

            var diagList = clip.StreamFile.StreamDiagnostics[pid];

            foreach (var diag in diagList)
            {
                var pointPosition = diag.Marker - clip.TimeIn + clip.RelativeTimeIn;

                var seconds = diag.Interval;
                var bits = diag.Bytes * 8.0;

                windowSecondsSum += seconds;
                windowSeconds.Enqueue(seconds);
                windowBitsSum += bits;
                windowBits.Enqueue(bits);

                if (windowSecondsSum > windowSize)
                {
                    var bitrate = windowBitsSum / windowSecondsSum / 1000000;

                    if (bitrate < pointMin) pointMin = bitrate;
                    if (bitrate > pointMax) pointMax = bitrate;
                    pointCount++;
                    pointAvg += bitrate;

                    for (var x = pointSeconds; x < (pointPosition - 1); x++)
                    {
                        var pointX = x - 1;
                        dataPoints.Add(new PlotMeasurement
                        {
                            Time = pointX,
                            Minimum = 0D,
                            Maximum = 0D,
                            Value = 0D
                        });
                        pointSeconds += 1;
                    }

                    if (pointPosition >= pointSeconds)
                    {
                        var pointTimeSeconds = pointSeconds - 1;
                        dataPoints.Add(new PlotMeasurement
                        {
                            Minimum = pointMin < double.MaxValue ? pointMin : 0D,
                            Maximum = pointMax,
                            Value = pointCount > 0 ? pointAvg / pointCount : 0D,
                            Time = pointTimeSeconds
                        });
                        pointMin = double.MaxValue;
                        pointMax = 0;
                        pointAvg = 0;
                        pointCount = 0;
                        pointSeconds += 1;
                    }

                    windowBitsSum -= windowBits.Dequeue();
                    windowSecondsSum -= windowSeconds.Dequeue();
                }

                if (pointPosition >= pointSeconds)
                {
                    for (var x = pointSeconds; x < (pointPosition - 1); x++)
                    {
                        var pointX = x - 1;
                        dataPoints.Add(new PlotMeasurement
                        {
                            Time = pointX,
                            Minimum = 0D,
                            Maximum = 0D,
                            Value = 0D
                        });
                        pointSeconds += 1;
                    }

                    var pointTimeSeconds = pointSeconds - 1;
                    dataPoints.Add(new PlotMeasurement
                    {
                        Minimum = pointMin < double.MaxValue ? pointMin : 0D,
                        Maximum = pointMax,
                        Value = pointCount > 0 ? pointAvg / pointCount : 0D,
                        Time = pointTimeSeconds
                    });
                    pointMin = double.MaxValue;
                    pointMax = 0;
                    pointAvg = 0;
                    pointCount = 0;
                    pointSeconds += 1;
                }
            }
        }

        for (var x = pointSeconds; x < playlist.TotalLength; x++)
        {
            dataPoints.Add(new PlotMeasurement
            {
                Time = x - 1,
                Minimum = 0D,
                Maximum = 0D,
                Value = 0D
            });
        }

        PlotViewModel.Legends.Add(new OxyPlot.Legends.Legend
        {
            LegendPlacement = LegendPlacement.Outside,
            LegendPosition = LegendPosition.TopLeft,
            LegendOrientation = LegendOrientation.Horizontal
        });

        var xMax = Math.Max(1D, playlist.TotalLength);
        var xAxis = new OxyPlot.Axes.TimeSpanAxis
        {
            Title = "Time",
            Key = "X",
            Position = AxisPosition.Bottom,
            Angle = -45,
            Minimum = 0D,
            Maximum = xMax,
            AbsoluteMinimum = 0D,
            AbsoluteMaximum = xMax,
            IsZoomEnabled = true,
            IsPanEnabled = true,
            MajorGridlineStyle = LineStyle.Solid
        };
        AttachXAxisHistory(xAxis, xMax);

        PlotViewModel.Axes.Add(xAxis);
        PlotViewModel.Axes.Add(new OxyPlot.Axes.LinearAxis
        {
            Title = "Bitrate (Mbps)",
            Key = "Y",
            Position = AxisPosition.Left,
            Minimum = 0D,
            AbsoluteMinimum = 0D,
            IsZoomEnabled = false,
            IsPanEnabled = false,
            MajorGridlineStyle = LineStyle.Solid
        });

        var avg = new OxyPlot.Series.LineSeries
        {
            Title = "Average",
            ItemsSource = dataPoints,
            DataFieldX = "Time",
            DataFieldY = "Value",
            StrokeThickness = 1,
            TrackerFormatString = "{0}\n{1}: {2:hh\\:mm\\:ss}\n{3}: {4:0.00} Mbps"
        };

        var max = new OxyPlot.Series.AreaSeries
        {
            Title = "Max / Min",
            ItemsSource = dataPoints,
            DataFieldX = "Time",
            DataFieldX2 = "Time",
            DataFieldY = "Maximum",
            DataFieldY2 = "Minimum",
            LineStyle = LineStyle.Solid,
            LineJoin = LineJoin.Round,
            TrackerFormatString = "{0}\n{1}: {2:hh\\:mm\\:ss}\nValue: {4:0.00} Mbps"
        };

        PlotViewModel.Series.Add(max);
        PlotViewModel.Series.Add(avg);
    }

    private void GenerateFrameSizeChart(TSPlaylistFile playlist, ushort pid, int angleIndex)
    {
        IsTimeSeriesChart = true;
        _unitText = "KB";

        PlotViewModel = new PlotModel
        {
            Title = "Video Frame Size (Min / Max)",
            PlotType = PlotType.XY
        };

        List<PlotMeasurement> dataPoints = new();

        var pointSeconds = 1D;
        var pointMin = double.MaxValue;
        var pointMax = 0D;
        var pointAvg = 0D;
        var pointCount = 0;

        foreach (var clip in playlist.StreamClips)
        {
            if (clip.AngleIndex != angleIndex ||
                clip.StreamFile?.StreamDiagnostics == null ||
                !clip.StreamFile.StreamDiagnostics.ContainsKey(pid))
            {
                continue;
            }

            var diagList = clip.StreamFile.StreamDiagnostics[pid];

            foreach (var diag in diagList)
            {
                if (diag.Tag == null) continue;

                var frameSize = diag.Bytes / 1024D;
                var pointPosition = diag.Marker - clip.TimeIn + clip.RelativeTimeIn;

                if (frameSize < pointMin) pointMin = frameSize;
                if (frameSize > pointMax) pointMax = frameSize;

                pointCount++;
                pointAvg += frameSize;

                if (pointPosition >= pointSeconds)
                {
                    for (var x = pointSeconds; x < (pointPosition - 1); x++)
                    {
                        var pointX = x - 1;
                        dataPoints.Add(new PlotMeasurement
                        {
                            Time = pointX,
                            Minimum = 0D,
                            Maximum = 0D,
                            Value = 0D
                        });
                        pointSeconds += 1;
                    }

                    var pointTimeSeconds = pointSeconds - 1;
                    dataPoints.Add(new PlotMeasurement
                    {
                        Minimum = pointMin < double.MaxValue ? pointMin : 0D,
                        Maximum = pointMax,
                        Value = pointCount > 0 ? pointAvg / pointCount : 0D,
                        Time = pointTimeSeconds
                    });
                    pointMin = double.MaxValue;
                    pointMax = 0;
                    pointAvg = 0;
                    pointCount = 0;
                    pointSeconds += 1;
                }
            }
        }

        for (var x = pointSeconds; x < playlist.TotalLength; x++)
        {
            dataPoints.Add(new PlotMeasurement
            {
                Time = x - 1,
                Minimum = 0D,
                Maximum = 0D,
                Value = 0D
            });
        }

        PlotViewModel.Legends.Add(new OxyPlot.Legends.Legend
        {
            LegendPlacement = LegendPlacement.Outside,
            LegendPosition = LegendPosition.TopLeft,
            LegendOrientation = LegendOrientation.Horizontal
        });

        var xMax = Math.Max(1D, playlist.TotalLength);
        var xAxis = new OxyPlot.Axes.TimeSpanAxis
        {
            Title = "Time",
            Key = "X",
            Position = AxisPosition.Bottom,
            Angle = -45,
            Minimum = 0D,
            Maximum = xMax,
            AbsoluteMinimum = 0D,
            AbsoluteMaximum = xMax,
            IsZoomEnabled = true,
            IsPanEnabled = true,
            MajorGridlineStyle = LineStyle.Solid
        };
        AttachXAxisHistory(xAxis, xMax);

        PlotViewModel.Axes.Add(xAxis);
        PlotViewModel.Axes.Add(new OxyPlot.Axes.LinearAxis
        {
            Title = "Size (KB)",
            Key = "Y",
            Position = AxisPosition.Left,
            Minimum = 0D,
            AbsoluteMinimum = 0D,
            IsZoomEnabled = false,
            IsPanEnabled = false,
            MajorGridlineStyle = LineStyle.Solid
        });

        var avg = new OxyPlot.Series.LineSeries
        {
            Title = "Average",
            ItemsSource = dataPoints,
            DataFieldX = "Time",
            DataFieldY = "Value",
            StrokeThickness = 1,
            TrackerFormatString = "{0}\n{1}: {2:hh\\:mm\\:ss}\n{3}: {4:0.00} KB"
        };

        var maxMin = new OxyPlot.Series.AreaSeries
        {
            Title = "Max / Min",
            ItemsSource = dataPoints,
            DataFieldX = "Time",
            DataFieldY = "Maximum",
            DataFieldX2 = "Time",
            DataFieldY2 = "Minimum",
            LineStyle = LineStyle.Solid,
            TrackerFormatString = "{0}\n{1}: {2:hh\\:mm\\:ss}\nValue: {4:0.00} KB"
        };

        PlotViewModel.Series.Add(maxMin);
        PlotViewModel.Series.Add(avg);
    }

    private void GenerateFrameTypeChart(TSPlaylistFile playlist, ushort pid, int angleIndex, bool isSizes)
    {
        IsTimeSeriesChart = false;
        _unitText = isSizes ? "KB" : string.Empty;

        Dictionary<string, double> frameCount = new();
        Dictionary<string, double> frameSizes = new();
        Dictionary<string, double> framePeaks = new();

        foreach (var clip in playlist.StreamClips)
        {
            if (clip.AngleIndex != angleIndex ||
                clip.StreamFile?.StreamDiagnostics == null ||
                !clip.StreamFile.StreamDiagnostics.ContainsKey(pid))
            {
                continue;
            }

            var diagList = clip.StreamFile.StreamDiagnostics[pid];

            foreach (var diag in diagList)
            {
                if (diag.Tag == null) continue;

                var frameType = diag.Tag;
                var frameSize = diag.Bytes / 1024D;

                if (!framePeaks.ContainsKey(frameType) || frameSize > framePeaks[frameType])
                {
                    framePeaks[frameType] = frameSize;
                }

                frameCount.TryAdd(frameType, 0);
                frameCount[frameType]++;

                frameSizes.TryAdd(frameType, 0);
                frameSizes[frameType] += frameSize;
            }
        }

        var items = new List<PlotBarItem>();

        for (var i = 0; i < frameCount.Keys.Count; i++)
        {
            var label = frameCount.Keys.ElementAt(i);
            var barItem = new PlotBarItem
            {
                Label = label,
                Value = isSizes ? frameSizes[label] / frameCount[label] : frameCount[label],
                Peak = framePeaks[label],
                IsExploded = false
            };
            items.Add(barItem);
        }

        if (isSizes)
        {
            PlotViewModel = new PlotModel
            {
                Title = "Video Frame Type Sizes",
                PlotType = PlotType.XY
            };

            PlotViewModel.Legends.Add(new OxyPlot.Legends.Legend
            {
                LegendPlacement = LegendPlacement.Outside,
                LegendPosition = LegendPosition.RightTop,
                LegendOrientation = LegendOrientation.Vertical
            });

            PlotViewModel.Axes.Add(new OxyPlot.Axes.CategoryAxis
            {
                Title = "Frame Type",
                Position = AxisPosition.Left,
                ItemsSource = items,
                LabelField = "Label",
                IsZoomEnabled = false,
                IsPanEnabled = false
            });
            PlotViewModel.Axes.Add(new OxyPlot.Axes.LinearAxis
            {
                Title = "Average / Peak Size (KB)",
                Position = AxisPosition.Bottom,
                Minimum = 0D,
                MinimumPadding = 0,
                MaximumPadding = 0.1,
                AbsoluteMinimum = 0,
                IsZoomEnabled = false,
                IsPanEnabled = false,
                MajorGridlineStyle = LineStyle.Solid
            });

            var averageBar = new OxyPlot.Series.BarSeries
            {
                Title = "Average",
                ItemsSource = items,
                ValueField = "Value",
                LabelFormatString = "{0:F0}",
                LabelPlacement = LabelPlacement.Outside
            };
            var peakBar = new OxyPlot.Series.BarSeries
            {
                Title = "Peak",
                ItemsSource = items,
                ValueField = "Peak",
                LabelFormatString = "{0:F0}",
                LabelPlacement = LabelPlacement.Outside
            };

            PlotViewModel.Series.Add(averageBar);
            PlotViewModel.Series.Add(peakBar);
        }
        else
        {
            PlotViewModel = new PlotModel
            {
                Title = "Video Frame Type Counts",
                PlotType = PlotType.XY
            };

            var pieSeries = new OxyPlot.Series.PieSeries
            {
                ItemsSource = items,
                IsExplodedField = "IsExploded",
                ValueField = "Value",
                LabelField = "Label",
                Diameter = 0.78,
                ExplodedDistance = 0,
                AngleSpan = 360,
                StartAngle = 0,
                InsideLabelFormat = "",
                OutsideLabelFormat = "{1} Frames\n{0:N0}\n({2:0.00}%)",
                TickLabelDistance = 10,
                TickHorizontalLength = 20,
                TickRadialLength = 20
            };

            PlotViewModel.Series.Add(pieSeries);
        }
    }

    private static Window GetOwnerWindow()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.Windows.OfType<ChartWindow>().LastOrDefault()
                   ?? desktop.Windows.LastOrDefault()
                   ?? desktop.MainWindow;
        }

        return MainWindow.Instance;
    }

    public async void CopyImageToClipboard()
    {
        if (PlotViewModel == null) return;

        var owner = GetOwnerWindow();
        var clipboard = owner != null ? TopLevel.GetTopLevel(owner)?.Clipboard : null;
        if (clipboard == null) return;

        Avalonia.Media.Imaging.Bitmap bitmap;
        try
        {
            ApplyTheme(PlotViewModel, darkTheme: false, forExport: true);
            var pngExport = new OxyPlot.Avalonia.PngExporter
            {
                Width = 1280,
                Height = 720,
                Background = OxyColors.White
            };
            bitmap = pngExport.ExportToBitmap(PlotViewModel);
        }
        finally
        {
            ApplyTheme(PlotViewModel, IsDarkThemeActive(), forExport: false);
            PlotViewModel.InvalidatePlot(false);
        }

        if (bitmap != null)
        {
            await clipboard.SetBitmapAsync(bitmap);
        }
    }

    public async void SaveImageAs()
    {
        if (PlotViewModel == null) return;

        var owner = GetOwnerWindow();
        if (owner?.StorageProvider == null) return;

        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Chart Image As",
            SuggestedFileName = _defaultFileName + ".png",
            DefaultExtension = "png",
            ShowOverwritePrompt = true,
            FileTypeChoices = new List<FilePickerFileType>
            {
                new("PNG Image (*.png)") { Patterns = new List<string> { "*.png" } },
                new("SVG Vector Image (*.svg)") { Patterns = new List<string> { "*.svg" } }
            }
        });

        if (file == null) return;

        var isSvg = string.Equals(Path.GetExtension(file.Name), ".svg", StringComparison.OrdinalIgnoreCase);

        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek)
        {
            stream.SetLength(0);
        }

        if (isSvg)
        {
            ExportSvg(stream);
        }
        else
        {
            try
            {
                ApplyTheme(PlotViewModel, darkTheme: false, forExport: true);
                var pngExporter = new OxyPlot.Avalonia.PngExporter
                {
                    Width = 1280,
                    Height = 720,
                    Background = OxyColors.White
                };
                pngExporter.Export(PlotViewModel, stream);
            }
            finally
            {
                ApplyTheme(PlotViewModel, IsDarkThemeActive(), forExport: false);
                PlotViewModel.InvalidatePlot(false);
            }
        }
    }

    internal void ExportSvg(Stream stream, double width = 1280, double height = 720)
    {
        if (PlotViewModel == null)
        {
            throw new InvalidOperationException("Chart PlotViewModel has not been initialized.");
        }

        try
        {
            ApplyTheme(PlotViewModel, darkTheme: false, forExport: true);
            OxyPlot.SvgExporter.Export(PlotViewModel, stream, width, height, isDocument: true);
        }
        finally
        {
            ApplyTheme(PlotViewModel, IsDarkThemeActive(), forExport: false);
            PlotViewModel.InvalidatePlot(false);
        }
    }

    internal string ExportToSvgString(double width = 1280, double height = 720)
    {
        using var ms = new MemoryStream();
        ExportSvg(ms, width, height);
        ms.Position = 0;
        using var reader = new StreamReader(ms, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
