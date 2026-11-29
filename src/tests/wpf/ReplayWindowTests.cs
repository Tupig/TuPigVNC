using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using TuPigVNC.Wpf;
using TuPigVNC.Wpf.Services;

namespace WpfFunctionalTests;

/// <summary>
/// 回放窗口测试：用真实录制的文件驱动窗口，验证播放/暂停/跳转。
///
/// 不依赖真实会话——录制器造的 .tvnc 就是回放器的输入，
/// 端到端验证「录了能放」。
/// </summary>
internal static partial class Program
{
    internal static class ReplayWindowTests
    {
        public static void TestReplayWindow()
        {
            using var temp = new TempDir();
            string path = Path.Combine(Path.GetDirectoryName(temp.FilePath)!, "replay.tvnc");

            // 先造一个 32×24 的录像：两帧 + 一个鼠标事件。
            // 必须隔一段时间再录第二帧，否则 Duration=0，一播放就结束，
            // 测不出「播放/暂停」的状态切换。
            using (var rec = new SessionRecorder(path, 32, 24))
            {
                byte[] block = new byte[8 * 8 * 4];
                for (int i = 0; i < block.Length; i += 4)
                {
                    block[i] = 0x40; block[i + 1] = 0x80; block[i + 2] = 0xC0; block[i + 3] = 0;
                }
                rec.RecordFrame(0, 0, 8, 8, block);
                Thread.Sleep(300);
                rec.RecordFrame(8, 8, 8, 8, block);
                rec.RecordPointer(5, 5, 1);
            }

            var win = new ReplayWindow(path);
            try
            {
                win.Show();
                win.UpdateLayout();
                Pump();

                var image = (Image)win.FindName("FrameImage");
                var position = (TextBlock)win.FindName("PositionText");
                var duration = (TextBlock)win.FindName("DurationText");
                var playPause = (TextBlock)win.FindName("PlayPauseText");
                var slider = (Slider)win.FindName("PositionSlider");

                Expect("画面控件存在", image is not null);
                Expect("初始位置 00:00", position.Text == "00:00", position.Text);
                Expect("时长已显示", duration.Text.Length > 0, duration.Text);
                Expect("初始按钮是「播放」", playPause.Text == "播放", playPause.Text);
                Expect("进度条上限为正", slider.Maximum > 0, slider.Maximum.ToString());

                // 播放：按钮变「暂停」。
                InvokePrivate(win, "PlayPause_Click", win.FindName("PlayPauseButton"),
                    new RoutedEventArgs());
                Pump();
                Expect("播放后变「暂停」", playPause.Text == "暂停", playPause.Text);

                // 再点暂停。
                InvokePrivate(win, "PlayPause_Click", win.FindName("PlayPauseButton"),
                    new RoutedEventArgs());
                Pump();
                Expect("暂停后变「播放」", playPause.Text == "播放", playPause.Text);

                // 从头播放：位置归零。
                InvokePrivate(win, "Restart_Click", win.FindName("RestartButton"),
                    new RoutedEventArgs());
                Pump();
                Expect("从头播放位置归零", position.Text == "00:00", position.Text);
                Expect("从头播放进入播放态", playPause.Text == "暂停", playPause.Text);
            }
            finally
            {
                win.Close();
                Pump();
            }
        }

        public static void TestReplayWindowRejectsBadFile()
        {
            using var temp = new TempDir();
            string dir = Path.GetDirectoryName(temp.FilePath)!;

            // 非录像文件：构造必须抛 InvalidDataException，
            // 由 MainWindow 接住给友好提示。
            string bad = Path.Combine(dir, "bad.tvnc");
            File.WriteAllBytes(bad, new byte[100]);

            bool threw = false;
            try { _ = new ReplayWindow(bad); }
            catch (InvalidDataException) { threw = true; }
            catch (Exception ex)
            {
                Fail("错误类型", $"期望 InvalidDataException，实际 {ex.GetType().Name}");
            }
            Expect("损坏文件被拒", threw);
        }

        private static void InvokePrivate(object target, string method, params object[] args)
        {
            var m = target.GetType().GetMethod(method,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!;
            m.Invoke(target, args);
        }

        private static void Pump(int milliseconds = 60)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var timer = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromMilliseconds(milliseconds),
                System.Windows.Threading.DispatcherPriority.Background,
                (_, _) => frame.Continue = false,
                System.Windows.Threading.Dispatcher.CurrentDispatcher);
            timer.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            timer.Stop();
        }
    }
}
