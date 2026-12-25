using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace MagpieTalk
{
    internal sealed class Dictation : IDisposable
    {
        private readonly Func<IRecorder> open;
        private readonly Magpie service;
        private readonly Indicator indicator;
        private readonly HoldButton button = new HoldButton();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private InputTarget target;
        private IRecorder recorder;
        private CancellationTokenSource pending;
        private bool preparing;
        private bool keyHeld;
        internal bool CopyOnly { get; set; }
        internal bool Smart { get; set; }
        internal Action<string> CopyText = text => System.Windows.Forms.Clipboard.SetDataObject(ClipboardData(text), true);

        internal static System.Windows.Forms.DataObject ClipboardData(string text)
        {
            var data = new System.Windows.Forms.DataObject();
            // Request exclusion from both Windows clipboard history and cloud sync.
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", false, new MemoryStream(new byte[] { 1 }));
            data.SetText(text, System.Windows.Forms.TextDataFormat.UnicodeText);
            return data;
        }
        internal bool Terminal { get; set; }
        internal Action OnHold;
        internal Action<bool> OnTranscription;
        private long started, nextMeter, hideAfter;

        internal Dictation(Magpie service, Func<IRecorder> open, Indicator indicator)
        {
            this.open = open;
            this.service = service;
            this.indicator = indicator;
        }

        internal void Notify(string text, bool warning)
        {
            indicator.Present(text, warning, false);
            hideAfter = clock.ElapsedMilliseconds + (warning ? 3200 : 1900);
        }

        private void ReleaseMicrophone()
        {
            if (recorder != null) recorder.Dispose();
            recorder = null;
        }

        internal void Cancel()
        {
            button.Block();
            preparing = false;
            if (target != null) target.Invalidate();
            target = null;
            if (pending != null) pending.Cancel();
            ReleaseMicrophone();
            indicator.Dismiss();
            hideAfter = 0;
        }

        internal void Tick(bool down, bool conflict, bool escape)
        {
            keyHeld = down;
            long now = clock.ElapsedMilliseconds;
            if (hideAfter != 0 && now >= hideAfter)
            {
                hideAfter = 0;
                indicator.Dismiss();
            }
            try
            {
                if (target != null && (escape || !target.SameWindow))
                {
                    bool visible = recorder != null || pending != null || preparing;
                    Cancel();
                    if (visible) Notify(escape ? "已取消" : "已切换窗口，取消听写", false);
                    return;
                }
                if (pending != null) return;
                if (recorder != null && now - started >= Wave.RecordingSeconds * 1000 && !conflict) down = false;
                switch (button.Sample(down, conflict || escape, now))
                {
                    case Gesture.Press:
                        target = Desktop.Capture(CopyOnly, Terminal);
                        if (target == null) button.Block();
                        return;
                    case Gesture.Cancel:
                        Cancel();
                        return;
                    case Gesture.Record:
                        if (OnHold != null) OnHold();
                        preparing = true;
                        hideAfter = 0;
                        if (!target.Ready) indicator.Present("正在确认输入框…", false, false);
                        break;
                    case Gesture.Release:
                        if (recorder == null) { Cancel(); return; }
                        byte[] samples = recorder.Finish();
                        ReleaseMicrophone();
                        button.Block();
                        Transcribe(samples, target);
                        return;
                }
                if (preparing && target.Ready)
                {
                    preparing = false;
                    if (target.Password) throw new InvalidDataException("密码框不支持听写");
                    if (!CopyOnly && !Smart && !target.Editable)
                        throw new InvalidDataException("未找到可编辑的输入框，请先点击输入区");
                    recorder = open();
                    if (!target.SameWindow) { Cancel(); return; }
                    recorder.Start();
                    started = clock.ElapsedMilliseconds;
                    nextMeter = started;
                    indicator.Present(!target.Editable ? "正在听   0:00    只复制" : "正在听   0:00    松开转写", false, true);
                    return;
                }
                if (recorder != null && now >= nextMeter)
                {
                    recorder.Poll();
                    indicator.Meter(recorder.Peak, (int)((now - started) / 1000));
                    nextMeter = now + 50;
                }
            }
            catch (Exception error)
            {
                Cancel();
                Notify(error is InvalidDataException ? error.Message : "录音失败，请检查默认麦克风", true);
            }
        }

        internal static bool TryCopy(string text, bool sameWindow, Action<string> copy)
        {
            if (!sameWindow || string.IsNullOrEmpty(text) || text.Length > 4096 || text != Magpie.SingleLine(text)) return false;
            try { copy(text); return true; }
            catch (System.Runtime.InteropServices.ExternalException) { return false; }
        }

        private async void Transcribe(byte[] samples, InputTarget destination)
        {
            var cancellation = new CancellationTokenSource();
            pending = cancellation;
            bool submitted = false, recognized = false;
            try
            {
                indicator.Present("Magpie 转写中   ·   Esc 取消", false, false);
                bool partial = false;
                string result = await service.RecognizeRecording(samples, cancellation.Token, delegate { submitted = true; },
                    number => indicator.Present("正在转写第 " + number + " 段   ·   Esc 取消", false, false), delegate { partial = true; });
                cancellation.Token.ThrowIfCancellationRequested();
                recognized = true;
                if (OnTranscription != null) OnTranscription(!partial);
                if (keyHeld || Desktop.Down(System.Windows.Forms.Keys.ControlKey) || Desktop.Down(System.Windows.Forms.Keys.ShiftKey) || Desktop.Down(System.Windows.Forms.Keys.Menu))
                {
                    indicator.Present("转写已完成，请松开快捷键", false, false);
                    while (keyHeld || Desktop.Down(System.Windows.Forms.Keys.ControlKey) || Desktop.Down(System.Windows.Forms.Keys.ShiftKey) || Desktop.Down(System.Windows.Forms.Keys.Menu))
                        await Task.Delay(40, cancellation.Token);
                }
                if (CopyOnly || (Smart && !destination.Editable))
                {
                    bool copied = TryCopy(result, destination.SameWindow, CopyText);
                    Notify(copied ? (partial ? "后续转写失败，已复制前文" : "已复制，请手动粘贴") : "复制失败，请检查窗口或剪贴板", !copied || partial);
                    return;
                }
                bool inserted = await destination.TryInsertAsync(result, cancellation.Token);
                if (!cancellation.IsCancellationRequested)
                {
                    if (inserted && partial) Notify("后续转写失败，已填入前文", true);
                    else if (inserted) indicator.Dismiss();
                    else Notify("输入焦点已变或写入受限，未自动重试", true);
                }
            }
            catch (Exception error)
            {
                if (cancellation.IsCancellationRequested) return;
                if (!recognized && OnTranscription != null && (submitted || error is HttpRequestException || error is OperationCanceledException)) OnTranscription(false);
                string message = "转写响应异常，请检查 Magpie";
                if (error is InvalidDataException) message = error.Message;
                if (error is HttpRequestException) message = "无法连接本机 Magpie，请确认它已运行";
                if (error is OperationCanceledException) message = "转写超时，请重试";
                Notify(message, true);
            }
            finally
            {
                Array.Clear(samples, 0, samples.Length);
                target = null;
                pending = null;
                cancellation.Dispose();
            }
        }

        public void Dispose()
        {
            Cancel();
            service.Dispose();
            indicator.Dispose();
        }
    }
}
