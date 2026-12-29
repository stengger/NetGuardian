using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class TableDetailsInteractionTests
{
    [Fact]
    public void 详情继承属性传播引起文本更新时不会同步重建行定义()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "NetworkPanel");
            var grid = (DataGrid)window.FindName("AdapterGrid");
            grid.ItemsSource = new[] { new { Name = "接口", Type = "无线", Status = "已连接", Ipv4 = "192.0.2.1", Gateway = "", DnsServers = "2001:4860:4860::8888" } };
            DesktopFixture.Layout(window, 1040, 660);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            DesktopFixture.Descendants(row).OfType<ToggleButton>().First().IsChecked = true;
            ExpansionInteractionTests.Settle(window);
            var details = DesktopFixture.Descendants(row).OfType<NetGuardian.App.Presentation.TableRowDetails>().Single();
            var value = details.Children.OfType<TextBox>().First();
            // 用继承的 Language 稳定重现日志中的“树遍历 → 绑定更新 → TextChanged”路径。
            value.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding("Language.IetfLanguageTag")
            {
                Mode = System.Windows.Data.BindingMode.OneWay,
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.Self)
            });
            details.Language = System.Windows.Markup.XmlLanguage.GetLanguage("fr-FR");
            ExpansionInteractionTests.Settle(window);
            Assert.Equal("fr-fr", value.Text);
            Assert.True(details.RowDefinitions.Count > 0);
            Assert.NotNull(System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(grid)!.GetChildren());
        });
    }

    [Theory]
    [InlineData("更新上下文")]
    [InlineData("刷新列表")]
    [InlineData("卸载详情")]
    public void 已展开详情刷新和回收时不会在树遍历中修改布局(string operation)
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "NetworkPanel");
            var grid = (DataGrid)window.FindName("AdapterGrid");
            var first = new { Name = "原接口", Type = "无线", Status = "已连接", Ipv4 = "192.0.2.1", Gateway = "", DnsServers = "2001:4860:4860::8888" };
            var second = new { Name = "更新接口", Type = "有线", Status = "未连接", Ipv4 = "192.0.2.2", Gateway = "", DnsServers = "2001:4860:4860::8844" };
            grid.ItemsSource = new[] { first };
            DesktopFixture.Layout(window, 1040, 660);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            DesktopFixture.Descendants(row).OfType<ToggleButton>().First().IsChecked = true;
            ExpansionInteractionTests.Settle(window);
            var details = DesktopFixture.Descendants(row).OfType<NetGuardian.App.Presentation.TableRowDetails>().Single();
            if (operation == "更新上下文") details.DataContext = second;
            else if (operation == "刷新列表") grid.ItemsSource = new[] { second };
            else row.DetailsTemplate = null;
            ExpansionInteractionTests.Settle(window);
            if (operation == "更新上下文")
                Assert.Contains(details.Children.OfType<TextBox>(), value => value.Text == "更新接口");
            // 异常之后仍需能够刷新、重新展开并显示最新原值。
            grid.ItemsSource = new[] { second };
            DesktopFixture.Layout(window, 1040, 660);
            row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            row.ClearValue(DataGridRow.DetailsTemplateProperty);
            DesktopFixture.Descendants(row).OfType<ToggleButton>().First().IsChecked = true;
            ExpansionInteractionTests.Settle(window);
            Assert.Contains(DesktopFixture.Descendants(row).OfType<TextBox>(), value => value.Text == "更新接口");
            Assert.NotNull(System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(grid)!.GetChildren());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 长详情减少短字段重复且标签在窄区域上下排列(bool compact)
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "NetworkPanel");
            var grid = (DataGrid)window.FindName("AdapterGrid");
            grid.Columns[5].Header = "DNS（IPv4 / IPv6）";
            grid.ItemsSource = new[] { new { Name = "接口名称", Type = "无线", Status = "已连接", Ipv4 = "192.0.2.1", Gateway = "192.0.2.254", DnsServers = string.Join("\n", Enumerable.Repeat("2001:4860:4860::8888", 10)) } };
            if (compact)
            {
                grid.Width = 420; grid.MinWidth = 0; grid.HorizontalAlignment = HorizontalAlignment.Left;
                foreach (var column in grid.Columns) { column.MinWidth = 0; column.Width = new DataGridLength(1, DataGridLengthUnitType.Star); }
            }
            DesktopFixture.Layout(window, 1040, 660);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            DesktopFixture.Descendants(row).OfType<ToggleButton>().First().IsChecked = true;
            ExpansionInteractionTests.Settle(window);
            var value = DesktopFixture.Descendants(row).OfType<TextBox>().Single(text => text.Text.Contains("2001:4860:4860::8888"));
            var host = (Grid)value.Parent;
            var label = host.Children.OfType<TextBlock>().Single(text => text.Text == "DNS（IPv4 / IPv6）");
            Assert.InRange(host.Children.OfType<TextBox>().Count(text => text.IsVisible), 2, 5);
            Assert.DoesNotContain(host.Children.OfType<TextBox>(), text => text.IsVisible && text.Text == "已连接");
            if (grid.Columns[1].Visibility != Visibility.Visible)
                Assert.Contains(host.Children.OfType<TextBox>(), text => text.IsVisible && text.Text == "无线");
            if (compact)
            {
                Assert.Equal(0, Grid.GetColumn(value));
                Assert.Equal(Grid.GetRow(label) + 1, Grid.GetRow(value));
            }
            else
            {
                Assert.Equal(1, Grid.GetColumn(value));
                Assert.True(label.ActualHeight <= label.FontSize * 1.8, $"标签被强制换行：{label.RenderSize}");
            }
            var scroll = DesktopFixture.Descendants(grid).OfType<ScrollViewer>().Single(viewer => viewer.Name == "DG_ScrollViewer");
            Assert.Equal(0, scroll.ScrollableWidth);
            DesktopFixture.Save(window, compact ? "details-label-compact.png" : "details-label-natural.png");
        });
    }

    [Fact]
    public void 详情分列显示全部字段且长值完整参与行高()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "NetworkPanel");
            var grid = (DataGrid)window.FindName("AdapterGrid");
            var longValue = string.Join("\n", Enumerable.Repeat("2001:4860:4860::8888 长地址清单", 20));
            grid.ItemsSource = new[] { new { Name = "含 空格的接口名称", Type = "无线", Status = "已连接", Ipv4 = "192.0.2.1", Gateway = "192.0.2.254", DnsServers = longValue } };
            DesktopFixture.Layout(window, 1040, 660);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            DesktopFixture.Descendants(row).OfType<ToggleButton>().First().IsChecked = true;
            ExpansionInteractionTests.Settle(window);
            var values = DesktopFixture.Descendants(row).OfType<TextBox>().ToArray();
            Assert.Equal(6, values.Length);
            var value = Assert.Single(values, text => text.Text.Contains("2001:4860:4860::8888"));
            Assert.Equal(longValue, value.Text);
            Assert.True(value.IsReadOnly && value.Focusable);
            Assert.True(value.ActualHeight > 160, $"长详情仍被截高：{value.ActualHeight}");
            Assert.Equal(ScrollBarVisibility.Disabled, value.VerticalScrollBarVisibility);
            var host = (Grid)value.Parent;
            Assert.Equal(1, Grid.GetColumn(value));
            var label = host.Children.OfType<TextBlock>().Single(text => text.IsVisible && Grid.GetRow(text) == Grid.GetRow(value));
            Assert.Equal(0, Grid.GetColumn(label));
            var scroll = DesktopFixture.Descendants(grid).OfType<ScrollViewer>().Single(viewer => viewer.Name == "DG_ScrollViewer");
            Assert.Equal(0, scroll.ScrollableWidth);
            DesktopFixture.Save(window, "details-long-expanded.png");
        });
    }

    [Fact]
    public void 普通行单击和回车空格共用同一展开状态()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "NetworkPanel");
            var grid = (DataGrid)window.FindName("AdapterGrid");
            grid.ItemsSource = new[] { new { Name = "接口", Type = "无线", Status = "已连接", Ipv4 = "192.0.2.1", Gateway = "", DnsServers = "" } };
            DesktopFixture.Layout(window, 1180, 760);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            var text = grid.Columns[0].GetCellContent(row);
            Click(text);
            ExpansionInteractionTests.Settle(window);
            var toggle = DesktopFixture.Descendants(row).OfType<ToggleButton>().First();
            Assert.Equal(Visibility.Visible, row.DetailsVisibility);
            Assert.True(toggle.IsChecked);
            Key(row, window, System.Windows.Input.Key.Enter);
            ExpansionInteractionTests.Settle(window);
            Assert.Equal(Visibility.Collapsed, row.DetailsVisibility);
            Assert.False(toggle.IsChecked);
            Key(row, window, System.Windows.Input.Key.Space);
            ExpansionInteractionTests.Settle(window);
            Assert.Equal(Visibility.Visible, row.DetailsVisibility);
            Assert.True(toggle.IsChecked);
            var value = DesktopFixture.Descendants(row).OfType<TextBox>().First();
            value.SelectAll();
            Click(value);
            Key(value, window, System.Windows.Input.Key.Space);
            Assert.Equal(Visibility.Visible, row.DetailsVisibility);
            Assert.NotEmpty(value.SelectedText);
        });
    }

    [Fact]
    public void 选择行不会改变内容边界和尺寸()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "NetworkPanel");
            var grid = (DataGrid)window.FindName("AdapterGrid");
            grid.ItemsSource = new[] { new { Name = "接口", Type = "无线", Status = "已连接", Ipv4 = "192.0.2.1", Gateway = "", DnsServers = "" } };
            DesktopFixture.Layout(window, 1040, 660);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            var text = grid.Columns[0].GetCellContent(row);
            var bounds = text.TransformToAncestor(row).TransformBounds(new Rect(text.RenderSize));
            row.IsSelected = true;
            window.UpdateLayout();
            Assert.Equal(bounds, text.TransformToAncestor(row).TransformBounds(new Rect(text.RenderSize)));
        });
    }

    [Fact]
    public void 详情展开收起期间保持可见并在结束后恢复自适应高度()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "NetworkPanel");
            var grid = (DataGrid)window.FindName("AdapterGrid");
            grid.ItemsSource = new[] { new { Name = "接口", Type = "无线", Status = "已连接", Ipv4 = "192.0.2.1", Gateway = "", DnsServers = "" } };
            DesktopFixture.Layout(window, 1180, 760);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            var toggle = DesktopFixture.Descendants(row).OfType<ToggleButton>().First();
            toggle.IsChecked = true;
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var presenter = DesktopFixture.Descendants(row).OfType<DataGridDetailsPresenter>().Single();
            Assert.True(DependencyPropertyHelper.GetValueSource(presenter, FrameworkElement.HeightProperty).IsAnimated);
            ExpansionInteractionTests.Settle(window);
            Assert.True(double.IsNaN(presenter.Height));
            var details = DesktopFixture.Descendants(presenter).OfType<NetGuardian.App.Presentation.TableRowDetails>().Single();
            Assert.True(presenter.ActualHeight >= details.ActualHeight && details.ActualHeight > 0, "详情实际内容被裁切。");
            toggle.IsChecked = false;
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.True(presenter.IsVisible);
            Assert.True(DependencyPropertyHelper.GetValueSource(presenter, FrameworkElement.HeightProperty).IsAnimated);
            ExpansionInteractionTests.Settle(window);
            Assert.False(presenter.IsVisible);
            Assert.Equal(Visibility.Collapsed, row.DetailsVisibility);
        });
    }

    [Theory]
    [InlineData("LogPanel", "LogGrid", Wpf.Ui.Appearance.ApplicationTheme.Light)]
    [InlineData("LogPanel", "LogGrid", Wpf.Ui.Appearance.ApplicationTheme.Dark)]
    [InlineData("NetworkPanel", "AdapterGrid", Wpf.Ui.Appearance.ApplicationTheme.Light)]
    [InlineData("NetworkPanel", "AdapterGrid", Wpf.Ui.Appearance.ApplicationTheme.Dark)]
    [InlineData("WifiPanel", "ProfileGrid", Wpf.Ui.Appearance.ApplicationTheme.Dark)]
    [InlineData("WifiPanel", "ProfileGrid", Wpf.Ui.Appearance.ApplicationTheme.Light)]
    public void 详情折叠时钟首帧前保持行高透明度和箭头角度(string page, string name, Wpf.Ui.Appearance.ApplicationTheme theme)
    {
        DesktopFixture.Run(window =>
        {
            var text = new NetGuardian.Core.Localization.Localizer();
            DesktopFixture.ShowPage(window, page);
            if (name == "LogGrid") DesktopLayoutTests.PrepareLogView(window, text, 1);
            var grid = (DataGrid)window.FindName(name);
            grid.ItemsSource = name switch
            {
                "LogGrid" => new[] { new NetGuardian.App.Presentation.UiLogEntry(DateTimeOffset.Now,
                    text.T("LogComputerRestartAccepted"), NetGuardian.App.Presentation.UiLogLevel.Information,
                    NetGuardian.App.Presentation.UiLogSource.Recovery, text) },
                "ProfileGrid" => new[] { new NetGuardian.Core.Models.WifiProfile { Ssid = "Test-WiFi-01", Priority = 1, CredentialSaved = true } },
                _ => new[] { new { Name = "接口", Type = "无线", Status = "已连接", Ipv4 = "192.0.2.1", Gateway = "", DnsServers = "" } }
            };
            DesktopFixture.Layout(window, 1040, 660);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            var presenter = DesktopFixture.Descendants(row).OfType<DataGridDetailsPresenter>().Single();
            row.DetailsVisibility = Visibility.Visible;
            UiTransitionWait.Settle(window);
            var header = DesktopFixture.Descendants(row).OfType<DataGridRowHeader>().Single();
            var glyph = DesktopFixture.Descendants(header).OfType<FrameworkElement>().Single(e => e.Name == "ExpansionGlyph");
            double Angle() => ((System.Windows.Media.RotateTransform)glyph.RenderTransform).Angle;
            Assert.Equal(90d, Angle());
            var height = presenter.ActualHeight;
            var expanded = row.ActualHeight;
            Assert.True(height > 0);
            DesktopFixture.Save(window, $"details-{name}-expanded-{theme}.png");

            row.DetailsVisibility = Visibility.Collapsed;
            // 动画时钟尚未给出值时，WPF 会使用基值完成布局。此刻不向调度器让出执行权。
            window.UpdateLayout();
            if (SystemParameters.ClientAreaAnimation)
            {
                DesktopFixture.Save(window, $"details-{name}-before-clock-{theme}.png");
                Assert.True(presenter.ActualHeight == height && presenter.Opacity == 1 && row.ActualHeight == expanded && Angle() == 90,
                    $"详情 {height} -> {presenter.ActualHeight}，不透明度 {presenter.Opacity}，行高 {expanded} -> {row.ActualHeight}，角度 {Angle()}");
            }
            UiTransitionWait.Settle(window);
            Assert.Equal(0d, Angle());
            Assert.False(((System.Windows.Media.RotateTransform)glyph.RenderTransform).HasAnimatedProperties);
            Assert.False(presenter.IsVisible);
            Assert.True(double.IsNaN(presenter.Height));
            Assert.Equal(1, presenter.Opacity);
            Assert.False(DependencyPropertyHelper.GetValueSource(presenter, FrameworkElement.HeightProperty).IsAnimated);
            Assert.False(DependencyPropertyHelper.GetValueSource(presenter, UIElement.OpacityProperty).IsAnimated);
        }, theme);
    }

    [Theory]
    [InlineData(960, 500, Wpf.Ui.Appearance.ApplicationTheme.Dark)]
    [InlineData(1180, 760, Wpf.Ui.Appearance.ApplicationTheme.Dark)]
    [InlineData(1180, 760, Wpf.Ui.Appearance.ApplicationTheme.Light)]
    public void 网络配置表首次展开再次展开和折叠逐帧单调无抖动(double width, double height, Wpf.Ui.Appearance.ApplicationTheme theme)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960;
            window.MinHeight = 500;
            DesktopFixture.ShowPage(window, "NetworkPanel");
            var grid = (DataGrid)window.FindName("AdapterGrid");
            grid.ItemsSource = new[]
            {
                new { Name = "vEthernet (Default Switch)", Type = "以太网", Status = "链路已连接", Ipv4 = "172.19.240.1", Gateway = "—", DnsServers = "IPv6  fec0:0:0:ffff::1, fec0:0:0:ffff::2, fec0:0:0:ffff::3" },
                new { Name = "WLAN", Type = "无线网络", Status = "链路已连接", Ipv4 = "192.168.31.89", Gateway = "192.168.31.1", DnsServers = "223.5.5.5, 114.114.114.114" }
            };
            DesktopFixture.Layout(window, width, height);
            using var framesRequested = new UiTransitionWait.FrameRequests(window);
            UiTransitionWait.Settle(window);

            var row0 = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            var row1 = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(1);
            var toggle = DesktopFixture.Descendants(row0).OfType<ToggleButton>().First();
            var glyph = DesktopFixture.Descendants(toggle).OfType<FrameworkElement>().Single(e => e.Name == "ExpansionGlyph");
            var presenter = DesktopFixture.Descendants(row0).OfType<DataGridDetailsPresenter>().Single();
            var initialGlyphY = glyph.TranslatePoint(new Point(glyph.ActualWidth / 2, glyph.ActualHeight / 2), row0).Y;
            Assert.True(presenter.ClipToBounds);

            static void AssertMonotonic(IReadOnlyList<double> samples, bool increasing, string phase, bool requireIntermediate = false, double low = 0, double high = 0)
            {
                Assert.True(samples.Count >= (requireIntermediate ? 4 : 2), $"{phase} 采样不足：{samples.Count}");
                const double tolerance = 1.5;
                for (var i = 1; i < samples.Count; i++)
                {
                    if (increasing)
                        Assert.True(samples[i] + tolerance >= samples[i - 1], $"{phase} 出现回缩抖动：{string.Join(" -> ", samples.Select(v => v.ToString("F1")))}");
                    else
                        Assert.True(samples[i] <= samples[i - 1] + tolerance, $"{phase} 出现回弹抖动：{string.Join(" -> ", samples.Select(v => v.ToString("F1")))}");
                }
                if (requireIntermediate && SystemParameters.ClientAreaAnimation)
                    Assert.Contains(samples, value => value > low + 2 && value < high - 2);
            }

            List<(double Row0Height, double Row1Top, double GlyphY)> RecordTransition(Action trigger)
            {
                var frames = new List<(double, double, double)>();
                void Sample() => frames.Add((row0.ActualHeight, row1.TranslatePoint(new Point(), grid).Y, glyph.TranslatePoint(new Point(glyph.ActualWidth / 2, glyph.ActualHeight / 2), row0).Y));
                UiTransitionWait.RecordFrames(window, trigger, Sample);
                return frames;
            }

            // 1) 首次展开
            var firstExpand = RecordTransition(() => toggle.IsChecked = true);
            Assert.True(row0.ActualHeight > 60, $"首次展开后高度异常：{row0.ActualHeight}");
            Assert.True(double.IsNaN(presenter.Height));
            var settledHeight = row0.ActualHeight;
            AssertMonotonic(firstExpand.Select(f => f.Row0Height).ToList(), increasing: true, $"首次展开({width})行高", requireIntermediate: true, low: 40, high: settledHeight);
            AssertMonotonic(firstExpand.Select(f => f.Row1Top).ToList(), increasing: true, $"首次展开({width})次行位置");
            Assert.All(firstExpand, f => Assert.InRange(f.GlyphY, initialGlyphY - 1.5, initialGlyphY + 1.5));
            DesktopFixture.Save(window, $"adapter-expanded-{theme}-{width}.png");

            // 2) 首次折叠
            var firstCollapse = RecordTransition(() => toggle.IsChecked = false);
            AssertMonotonic(firstCollapse.Select(f => f.Row0Height).ToList(), increasing: false, $"首次折叠({width})行高", requireIntermediate: true, low: 40, high: settledHeight);
            AssertMonotonic(firstCollapse.Select(f => f.Row1Top).ToList(), increasing: false, $"首次折叠({width})次行位置");
            Assert.All(firstCollapse, f => Assert.InRange(f.GlyphY, initialGlyphY - 1.5, initialGlyphY + 1.5));
            Assert.InRange(row0.ActualHeight, 39, 41);
            Assert.False(presenter.IsVisible);

            // 3) 再次展开
            var secondExpand = RecordTransition(() => toggle.IsChecked = true);
            AssertMonotonic(secondExpand.Select(f => f.Row0Height).ToList(), increasing: true, $"再次展开({width})行高", requireIntermediate: true, low: 40, high: settledHeight);
            AssertMonotonic(secondExpand.Select(f => f.Row1Top).ToList(), increasing: true, $"再次展开({width})次行位置");
            Assert.InRange(row0.ActualHeight, settledHeight - 1.5, settledHeight + 1.5);
            Assert.True(double.IsNaN(presenter.Height));

            // 4) 动画中途快速反向（进入中间高度后立刻重新展开，验证反转后连续单调回到自然高度）
            toggle.IsChecked = false;
            if (SystemParameters.ClientAreaAnimation)
            {
                var reachedMid = UiTransitionWait.UntilFrame(() => row0.ActualHeight > 45 && row0.ActualHeight < settledHeight - 5, 300);
                Assert.True(reachedMid, $"折叠未进入中间高度：{row0.ActualHeight}");
            }
            var reverseHeight = row0.ActualHeight;
            var reverseExpand = RecordTransition(() => toggle.IsChecked = true);
            AssertMonotonic(reverseExpand.Select(f => f.Row0Height).ToList(), increasing: true, $"中途反转展开({width})行高");
            if (SystemParameters.ClientAreaAnimation)
            {
                Assert.True(reverseExpand.Count >= 3, $"中途反转渲染帧不足：{reverseExpand.Count}");
                Assert.True(reverseExpand[1].Row0Height >= reverseHeight - 2, $"反转首帧回落：{reverseHeight:F1} -> {reverseExpand[1].Row0Height:F1}");
            }
            Assert.Equal(Visibility.Visible, row0.DetailsVisibility);
            Assert.InRange(row0.ActualHeight, settledHeight - 1.5, settledHeight + 1.5);
            Assert.True(double.IsNaN(presenter.Height));

            toggle.IsChecked = false;
            ExpansionInteractionTests.Settle(window);
            Assert.Equal(Visibility.Collapsed, row0.DetailsVisibility);
            Assert.InRange(row0.ActualHeight, 39, 41);
            Assert.False(presenter.IsVisible);
        }, theme);
    }

    [Fact]
    public void 详情动画在进度回拨时保持方向并允许独立反向()
    {
        var first = new NetGuardian.App.Presentation.ResultTableInteraction.DetailsEase();
        var reverse = new NetGuardian.App.Presentation.ResultTableInteraction.DetailsEase();
        Assert.Equal(0, first.Ease(0));
        var previous = first.Ease(.42);
        Assert.Equal(.3528, previous, 4);
        Assert.Equal(previous, first.Ease(.39));
        Assert.Equal(.5, first.Ease(.5));
        Assert.Equal(.5, first.Ease(.48));
        Assert.Equal(.02, reverse.Ease(.1), 4);
        Assert.Equal(1, first.Ease(1));
        Assert.Equal(1, first.Ease(.95));
    }

    [Fact]
    public void WiFi紧凑详情首次展开再次展开和折叠逐帧单调无抖动()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "WifiPanel");
            var grid = (DataGrid)window.FindName("ProfileGrid");
            grid.ItemsSource = new[]
            {
                new NetGuardian.Core.Models.WifiProfile { Ssid = "Lab-5G-Primary", Priority = 1, CredentialSaved = true, FailureCount = 2 },
                new NetGuardian.Core.Models.WifiProfile { Ssid = "Lab-Backup", Priority = 2, CredentialSaved = false }
            };
            DesktopFixture.Layout(window, 1180, 758);
            using var framesRequested = new UiTransitionWait.FrameRequests(window);
            UiTransitionWait.Settle(window);

            var row0 = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            var row1 = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(1);
            var rowHeader = DesktopFixture.Descendants(row0).OfType<DataGridRowHeader>().Single();
            var toggle = DesktopFixture.Descendants(rowHeader).OfType<ToggleButton>().Single();
            var glyph = DesktopFixture.Descendants(toggle).OfType<FrameworkElement>().Single(e => e.Name == "ExpansionGlyph");
            var presenter = DesktopFixture.Descendants(row0).OfType<DataGridDetailsPresenter>().Single();
            var initialGlyphY = glyph.TranslatePoint(new Point(glyph.ActualWidth / 2, glyph.ActualHeight / 2), row0).Y;

            List<(double Row0Height, double Row1Top, double GlyphY)> RecordTransition(Action trigger)
            {
                var frames = new List<(double, double, double)>();
                void Sample() => frames.Add((row0.ActualHeight, row1.TranslatePoint(new Point(), grid).Y, glyph.TranslatePoint(new Point(glyph.ActualWidth / 2, glyph.ActualHeight / 2), row0).Y));
                UiTransitionWait.RecordFrames(window, trigger, Sample);
                return frames;
            }

            static void AssertMonotonic(IReadOnlyList<double> samples, bool increasing, string phase, bool requireIntermediate = false, double low = 0, double high = 0)
            {
                Assert.True(samples.Count >= (requireIntermediate ? 4 : 2), $"{phase} 采样不足：{samples.Count}");
                const double tolerance = 1.5;
                for (var i = 1; i < samples.Count; i++)
                {
                    if (increasing)
                        Assert.True(samples[i] + tolerance >= samples[i - 1], $"{phase} 抖动：{string.Join(" -> ", samples.Select(v => v.ToString("F1")))}");
                    else
                        Assert.True(samples[i] <= samples[i - 1] + tolerance, $"{phase} 抖动：{string.Join(" -> ", samples.Select(v => v.ToString("F1")))}");
                }
                if (requireIntermediate && SystemParameters.ClientAreaAnimation)
                    Assert.Contains(samples, value => value > low + 2 && value < high - 2);
            }

            var firstExpand = RecordTransition(() => toggle.IsChecked = true);
            Assert.True(row0.ActualHeight > 50);
            Assert.True(double.IsNaN(presenter.Height));
            var settled = row0.ActualHeight;
            AssertMonotonic(firstExpand.Select(f => f.Row0Height).ToList(), increasing: true, "WiFi 首次展开", requireIntermediate: true, low: 40, high: settled);
            AssertMonotonic(firstExpand.Select(f => f.Row1Top).ToList(), increasing: true, "WiFi 首次展开次行位置");
            Assert.All(firstExpand, f => Assert.InRange(f.GlyphY, initialGlyphY - 1.5, initialGlyphY + 1.5));

            var firstCollapse = RecordTransition(() => toggle.IsChecked = false);
            AssertMonotonic(firstCollapse.Select(f => f.Row0Height).ToList(), increasing: false, "WiFi 折叠", requireIntermediate: true, low: 40, high: settled);
            AssertMonotonic(firstCollapse.Select(f => f.Row1Top).ToList(), increasing: false, "WiFi 折叠次行位置");
            Assert.All(firstCollapse, f => Assert.InRange(f.GlyphY, initialGlyphY - 1.5, initialGlyphY + 1.5));
            Assert.InRange(row0.ActualHeight, 39, 41);

            var secondExpand = RecordTransition(() => toggle.IsChecked = true);
            AssertMonotonic(secondExpand.Select(f => f.Row0Height).ToList(), increasing: true, "WiFi 再次展开", requireIntermediate: true, low: 40, high: settled);
            AssertMonotonic(secondExpand.Select(f => f.Row1Top).ToList(), increasing: true, "WiFi 再次展开次行位置");
            Assert.InRange(row0.ActualHeight, settled - 1.5, settled + 1.5);

            // 中途反转：折叠进入中间高度后立即重新展开，确认反转后不回落至 40 且单调恢复自然高度。
            toggle.IsChecked = false;
            if (SystemParameters.ClientAreaAnimation)
            {
                var reachedMid = UiTransitionWait.UntilFrame(() => row0.ActualHeight > 43 && row0.ActualHeight < settled - 3, 300);
                Assert.True(reachedMid, $"WiFi 折叠未进入中间高度：{row0.ActualHeight}");
            }
            var wifiReverseHeight = row0.ActualHeight;
            var wifiReverseExpand = RecordTransition(() => toggle.IsChecked = true);
            AssertMonotonic(wifiReverseExpand.Select(f => f.Row0Height).ToList(), increasing: true, "WiFi 中途反转展开");
            if (SystemParameters.ClientAreaAnimation)
            {
                Assert.True(wifiReverseExpand.Count >= 3, $"WiFi 中途反转渲染帧不足：{wifiReverseExpand.Count}");
                Assert.True(wifiReverseExpand[1].Row0Height >= wifiReverseHeight - 2, $"WiFi 反转首帧回落：{wifiReverseHeight:F1} -> {wifiReverseExpand[1].Row0Height:F1}");
            }
            Assert.InRange(row0.ActualHeight, settled - 1.5, settled + 1.5);
            Assert.True(double.IsNaN(presenter.Height));
        });
    }

    [Fact]
    public void 挂载前展开禁用交互和Hidden可见性均保持自然高度()
    {
        DesktopFixture.Run(window =>
        {
            // 1) RowDetailsVisibilityMode = Visible 在挂载前完成布局，不应卡在 Height=0 / Opacity=0。
            var preloaded = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                RowDetailsVisibilityMode = DataGridRowDetailsVisibilityMode.Visible,
                RowStyle = (Style)window.FindResource("GridRowStyle"),
                RowDetailsTemplate = new DataTemplate
                {
                    VisualTree = new FrameworkElementFactory(typeof(Border))
                }
            };
            preloaded.RowDetailsTemplate.VisualTree.SetValue(FrameworkElement.HeightProperty, 80d);
            preloaded.Columns.Add(new DataGridTextColumn { Header = "名称", Binding = new System.Windows.Data.Binding("Name") });
            preloaded.ItemsSource = new[] { new { Name = "预展开行" } };
            NetGuardian.App.Presentation.ResultTableInteraction.SetIsEnabled(preloaded, true);
            preloaded.Measure(new Size(600, 400));
            preloaded.Arrange(new Rect(0, 0, 600, 400));
            ((Panel)window.Content).Children.Add(preloaded);
            window.UpdateLayout();
            ExpansionInteractionTests.Settle(window);
            var preloadedRow = (DataGridRow)preloaded.ItemContainerGenerator.ContainerFromIndex(0);
            var preloadedPresenter = DesktopFixture.Descendants(preloadedRow).OfType<DataGridDetailsPresenter>().Single();
            Assert.Equal(Visibility.Visible, preloadedPresenter.Visibility);
            Assert.Equal(1d, preloadedPresenter.Opacity);
            Assert.True(double.IsNaN(preloadedPresenter.Height));
            Assert.InRange(preloadedPresenter.ActualHeight, 79, 81);
            ((Panel)window.Content).Children.Remove(preloaded);

            // 2) 展开等待期间禁用交互，以及设置 Hidden 可见性均能正确恢复自然态。
            DesktopFixture.ShowPage(window, "NetworkPanel");
            var grid = (DataGrid)window.FindName("AdapterGrid");
            grid.ItemsSource = new[] { new { Name = "接口", Type = "无线", Status = "已连接", Ipv4 = "192.0.2.1", Gateway = "192.0.2.254", DnsServers = "223.5.5.5" } };
            DesktopFixture.Layout(window, 1180, 760);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            var presenter = DesktopFixture.Descendants(row).OfType<DataGridDetailsPresenter>().Single();

            row.DetailsVisibility = Visibility.Visible;
            NetGuardian.App.Presentation.ResultTableInteraction.SetIsEnabled(grid, false);
            row.DetailsVisibility = Visibility.Collapsed;
            ExpansionInteractionTests.Settle(window);
            row.DetailsVisibility = Visibility.Visible;
            ExpansionInteractionTests.Settle(window);
            Assert.Equal(Visibility.Visible, presenter.Visibility);
            Assert.Equal(1d, presenter.Opacity);
            Assert.True(double.IsNaN(presenter.Height));
            Assert.True(presenter.ActualHeight > 20, $"禁用交互后详情高度未恢复：{presenter.ActualHeight}");

            NetGuardian.App.Presentation.ResultTableInteraction.SetIsEnabled(grid, true);
            row.DetailsVisibility = Visibility.Collapsed;
            ExpansionInteractionTests.Settle(window);
            row.DetailsVisibility = Visibility.Hidden;
            ExpansionInteractionTests.Settle(window);
            Assert.Equal(Visibility.Hidden, presenter.Visibility);
            Assert.Equal(1d, presenter.Opacity);
            Assert.True(double.IsNaN(presenter.Height));

            // 从 Hidden 切换至 Collapsed 直接隐藏，不应先闪现为 Visible。
            row.DetailsVisibility = Visibility.Collapsed;
            Assert.Equal(Visibility.Collapsed, presenter.Visibility);
            ExpansionInteractionTests.Settle(window);
            Assert.Equal(Visibility.Collapsed, presenter.Visibility);
        });
    }

    [Fact]
    public void 关闭系统动画时详情直接切换到自然状态()
    {
        var previous = NetGuardian.App.Presentation.ResultTableInteraction.ClientAreaAnimationEnabled;
        NetGuardian.App.Presentation.ResultTableInteraction.ClientAreaAnimationEnabled = () => false;
        try
        {
            DesktopFixture.Run(window =>
            {
                DesktopFixture.ShowPage(window, "NetworkPanel");
                var grid = (DataGrid)window.FindName("AdapterGrid");
                grid.ItemsSource = new[] { new { Name = "无动画接口", Type = "无线", Status = "已连接", Ipv4 = "192.0.2.1", Gateway = "", DnsServers = "223.5.5.5" } };
                DesktopFixture.Layout(window, 1180, 760);
                var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
                var toggle = DesktopFixture.Descendants(row).OfType<ToggleButton>().First();
                var presenter = DesktopFixture.Descendants(row).OfType<DataGridDetailsPresenter>().Single();

                toggle.IsChecked = true;
                ExpansionInteractionTests.Settle(window);
                Assert.Equal(Visibility.Visible, row.DetailsVisibility);
                Assert.Equal(Visibility.Visible, presenter.Visibility);
                Assert.True(double.IsNaN(presenter.Height));
                Assert.Equal(1d, presenter.Opacity);
                Assert.False(DependencyPropertyHelper.GetValueSource(presenter, FrameworkElement.HeightProperty).IsAnimated);

                toggle.IsChecked = false;
                ExpansionInteractionTests.Settle(window);
                Assert.Equal(Visibility.Collapsed, row.DetailsVisibility);
                Assert.Equal(Visibility.Collapsed, presenter.Visibility);
                Assert.True(double.IsNaN(presenter.Height));
            });
        }
        finally
        {
            NetGuardian.App.Presentation.ResultTableInteraction.ClientAreaAnimationEnabled = previous;
        }
    }

    [Fact]
    public void 无行头表格的整行点击不会展开隐藏详情()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "DnsPanel");
            var grid = (DataGrid)window.FindName("DnsGrid");
            grid.ItemsSource = new[] { new { Adapter = "DNS adapter", Servers = "192.0.2.53", Source = "DHCP", Status = "Connected", LinkState = "Up" } };
            DesktopFixture.Layout(window, 1180, 760);
            Assert.Equal(DataGridHeadersVisibility.Column, grid.HeadersVisibility);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);

            Click(grid.Columns[0].GetCellContent(row));
            ExpansionInteractionTests.Settle(window);

            Assert.Equal(Visibility.Collapsed, row.DetailsVisibility);
        });
    }

    [Fact]
    public void 大量结果启用回收并在滚动后重新绑定正确项目()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "NetworkPanel");
            var grid = (DataGrid)window.FindName("AdapterGrid");
            grid.Height = 240;
            grid.EnableRowVirtualization = true;
            grid.SetValue(VirtualizingPanel.IsVirtualizingProperty, true);
            grid.SetValue(VirtualizingPanel.VirtualizationModeProperty, VirtualizationMode.Recycling);
            var items = Enumerable.Range(1, 80).Select(i => new
            {
                Name = $"Adapter-{i:D2}", Type = "Wi-Fi", Status = "Connected", Ipv4 = $"192.0.2.{i}", Gateway = "192.0.2.1", DnsServers = "192.0.2.53"
            }).ToArray();
            grid.ItemsSource = items;
            DesktopFixture.Layout(window, 1180, 760);
            var scroll = DesktopFixture.Descendants(grid).OfType<ScrollViewer>().Single(viewer => viewer.Name == "DG_ScrollViewer");
            var initiallyRealized = DesktopFixture.Descendants(grid).OfType<DataGridRow>().Count();
            Assert.InRange(initiallyRealized, 1, items.Length - 1);

            grid.ScrollIntoView(items[^1]);
            scroll.ScrollToBottom();
            window.UpdateLayout();
            ExpansionInteractionTests.Settle(window);
            var lastRow = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(items.Length - 1));
            Assert.Equal("Adapter-80", lastRow.Item!.GetType().GetProperty("Name")!.GetValue(lastRow.Item));

            scroll.ScrollToTop();
            grid.ScrollIntoView(items[0]);
            window.UpdateLayout();
            ExpansionInteractionTests.Settle(window);
            var firstRow = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.Equal("Adapter-01", firstRow.Item!.GetType().GetProperty("Name")!.GetValue(firstRow.Item));
            Assert.True(DesktopFixture.Descendants(grid).OfType<DataGridRow>().Count() < items.Length);
        });
    }

    internal static void Click(UIElement element)
    {
        element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });
        element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseUpEvent });
    }

    internal static void Key(UIElement element, Window window, Key key) => element.RaiseEvent(
        new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
}
