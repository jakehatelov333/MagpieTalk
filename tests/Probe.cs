using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;
using MagpieTalk;

internal static class Probe
{
    private const string sentence = "你好，今天是星期三。这是一段中文语音输入测试。";
    private static byte[] speech;
    private static int opened, finished, closed, sent;
    private static int status = 1;

    private static void Assert(bool condition, string label)
    {
        if (!condition) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }

    private static byte[] MakeAudio()
    {
        using (var stream = new MemoryStream())
        using (var synth = new SpeechSynthesizer())
        {
            synth.SelectVoiceByHints(VoiceGender.NotSet, VoiceAge.NotSet, 0, System.Globalization.CultureInfo.GetCultureInfo("zh-CN"));
            synth.SetOutputToAudioStream(stream, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            synth.Speak(sentence);
            synth.SetOutputToNull();
            return stream.ToArray();
        }
    }

    // Only live mode needs a speech synthesizer. Mock requests use generated PCM.
    private static byte[] TestSignal()
    {
        var samples = new byte[Wave.BytesPerSecond * 2];
        for (int i = 0; i < samples.Length; i += 2)
            samples[i + 1] = (byte)((i / 32) % 2 == 0 ? 4 : 252);
        return samples;
    }

    private sealed class Fixture : IRecorder
    {
        public int Peak { get {return 6500;} }
        public void Start() {opened++;}
        public void Poll() { }
        public byte[] Finish() {finished++; return (byte[])speech.Clone();}
        public void Dispose() {closed++;}
    }

    private sealed class Simulated : HttpMessageHandler
    {
        public string response = "{\"text\":\"试写\\r\\n中文\\tOK\"}";
        public HttpStatusCode code = HttpStatusCode.OK;
        public bool wrongServer;
        public bool hang;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if(request.RequestUri.AbsoluteUri == "http://127.0.0.1:3425/api/hello" && request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(wrongServer?"{}":"{\"name\":\"magpie\"}")};
            sent++;
            if(request.RequestUri.AbsoluteUri != "http://127.0.0.1:3425/v1/audio/transcriptions" || request.Method != HttpMethod.Post) throw new Exception("wrong endpoint");
            byte[] payload=await request.Content.ReadAsByteArrayAsync();
            string header=Encoding.ASCII.GetString(payload,0,Math.Min(payload.Length,400));
            if(!header.Contains("name=\"file\"; filename=\"voice.wav\"")||header.Contains("name=\"model\"")|| !header.Contains("audio/wav")||!header.Contains("RIFF")||request.Headers.Authorization!=null) throw new Exception("bad request shape");
            if(hang) await Task.Delay(12000,token);
            return new HttpResponseMessage(code){Content=new StringContent(response,Encoding.UTF8,"application/json")};
        }
    }

    private static void Reject(Magpie service,byte[] samples,string name)
    {
        try {service.RecognizeAsync(samples,CancellationToken.None).GetAwaiter().GetResult();}
        catch(InvalidDataException){Console.WriteLine("PASS " + name);return;}
        throw new Exception(name);
    }

    private static void Checks()
    {
        foreach (var key in new[] { Keys.C, Keys.V, Keys.X, Keys.A, Keys.Z, Keys.S, Keys.Tab, Keys.Return, Keys.Left, Keys.Delete, Keys.Space })
            Assert(Desktop.ShortcutConflict(Keys.RControlKey, pressed=>pressed==Keys.RControlKey || pressed==key), "reject Ctrl+"+key);
        Assert(!Desktop.ShortcutConflict(Keys.RControlKey, pressed=>pressed==Keys.RControlKey),"bare right Ctrl");
        Assert(!Desktop.ShortcutConflict(Keys.F8, pressed=>pressed==Keys.F8) && Desktop.ShortcutConflict(Keys.F8, pressed=>pressed==Keys.RControlKey || pressed==Keys.F8),"F8 and Ctrl+F8 are distinct");
        Assert(Desktop.TerminalAllowed(true,"TermControl","WindowsTerminal"),"Windows Terminal opt-in");
        Assert(!Desktop.TerminalAllowed(false,"TermControl","WindowsTerminal"),"respect disabled terminal output");
        Assert(!Desktop.TerminalAllowed(true,"TermControl","Other"),"reject other host");
        Assert(!Desktop.TerminalAllowed(true,"Pane","WindowsTerminal"),"reject other pane");
        var chord = Keys.Control | Keys.Shift | Keys.J;
        Assert(WritingPad.ParseKey(chord.ToString()) == chord, "chord settings round trip");
        Assert(SpeechKey.Matches(chord, key => key == Keys.ControlKey || key == Keys.ShiftKey), "exact modifiers");
        Assert(!SpeechKey.Matches(chord, key => key == Keys.ControlKey), "missing modifier");
        Assert(!SpeechKey.Matches(chord, key => key == Keys.ControlKey || key == Keys.ShiftKey || key == Keys.Menu), "extra modifier");
        Assert(!SpeechKey.Allowed(Keys.Escape) && !SpeechKey.Allowed(Keys.Alt | Keys.F4), "reserved keys");
        var button=new HoldButton();
        string copied = null;
        Action<string> save = value => copied = value;
        var payload = Dictation.ClipboardData("中文 Test 123");
        var flag = payload.GetData("ExcludeClipboardContentFromMonitorProcessing", false) as MemoryStream;
        Assert(flag != null && flag.Length > 0, "exclude transcript from Windows clipboard history and sync");
        Assert(payload.GetText(TextDataFormat.UnicodeText) == "中文 Test 123", "Unicode clipboard payload");
        Assert(!Dictation.TryCopy("测试",false,save) && copied == null,"changed window prevents copy");
        Assert(!Dictation.TryCopy("测试\r\n",true,save) && copied == null,"reject terminal newline");
        Assert(!Dictation.TryCopy("测试",true,value => { throw new System.Runtime.InteropServices.ExternalException(); }),"busy clipboard fails safely");
        Assert(Dictation.TryCopy("中文 Test 123",true,save) && copied == "中文 Test 123","terminal copy preserves text");
        Assert(button.Sample(true,false,0)==Gesture.None && button.Sample(false,false,1)==Gesture.None,"ignore a key already held at launch");
        Assert(button.Sample(true,false,10)==Gesture.Press && button.Sample(false,false,130)==Gesture.Cancel,"tap does not record");
        button.Sample(true,false,200); button.Sample(true,true,220);
        Assert(button.Sample(true,false,900)==Gesture.None && button.Sample(false,false,930)==Gesture.None,"combination cancels until release");
        Assert(button.Sample(true,false,1000)==Gesture.Press && button.Sample(true,false,1249)==Gesture.None && button.Sample(true,false,1250)==Gesture.Record && button.Sample(true,false,1800)==Gesture.None && button.Sample(false,false,2000)==Gesture.Release,"single hold, exactly one start and release");
        button.Sample(true,false,2200); button.Sample(true,false,2500);
        Assert(button.Sample(true,true,2600)==Gesture.Cancel && button.Sample(false,false,2700)==Gesture.None,"interrupt while recording");
        byte[] wav=Wave.Encode(speech);
        Assert(wav.Length>32044 && Encoding.ASCII.GetString(wav,0,4)=="RIFF" && BitConverter.ToInt32(wav,4)==wav.Length-8 && BitConverter.ToInt32(wav,24)==16000 && BitConverter.ToInt32(wav,40)==speech.Length && BitConverter.ToInt16(wav,22)==1 && BitConverter.ToInt16(wav,34)==16,"16 kHz mono PCM16 WAV");
        bool limited=false;
        try {Wave.Encode(new byte[Wave.BytesPerSecond * 60+2]);} catch(InvalidDataException){limited=true;}
        Assert(limited,"audio size bound");
        foreach (int seconds in new[] { 60, 61, 300 })
        {
            var fake = new Simulated { response = "{\"text\":\"第一段\"}" };
            using (var service = new Magpie(fake))
            {
                var input = new byte[Wave.BytesPerSecond * seconds];
                for (int offset = 0; offset < input.Length; offset += 2) input[offset] = 64;
                int posts = 0;
                bool partial = false;
                string result = service.RecognizeRecording(input, CancellationToken.None, () => posts++,
                    number => { if (number == 2) fake.response = "{\"text\":\"后文\"}"; }, () => partial = true).GetAwaiter().GetResult();
                Assert(!partial && posts == (seconds+59)/60 && result.StartsWith("第一段") && (seconds==60 || result.EndsWith("后文")), "ordered transcription seconds="+seconds);
                if (seconds == 61) {
                    fake.response = "{\"text\":\"前文\"}";
                    result = service.RecognizeRecording(input, CancellationToken.None, delegate {},
                        number => { if (number==2) fake.code=HttpStatusCode.BadGateway; }, () => partial=true).GetAwaiter().GetResult();
                    Assert(partial && result=="前文", "preserve prefix on second request failure");
                }
            }
        }
        sent=0;
        var mock=new Simulated();
        using (var client=new Magpie(mock))
        {
            Reject(client,new byte[16000],"silent audio");
            Reject(client,new byte[300],"short audio");
            mock.wrongServer=true;
            Reject(client,speech,"reject wrong gateway");
            Assert(sent==0,"no audio posted on rejections");
            mock.wrongServer=false;
            string filtered=client.RecognizeAsync(speech,CancellationToken.None).GetAwaiter().GetResult();
            Assert(filtered=="试写 中文 OK" && sent==1,"quoted multipart, automatic model, no Enter or Tab");
            mock.response="{}"; Reject(client,speech,"empty transcript");
            mock.code=HttpStatusCode.Unauthorized; Reject(client,speech,"authorization failure");
            mock.code=HttpStatusCode.BadGateway; Reject(client,speech,"upstream failure");
            mock.code=HttpStatusCode.OK;
            mock.hang=true;
            using(var cancel=new CancellationTokenSource(150))
            {
                bool stopped=false;
                try {client.RecognizeAsync(speech,cancel.Token).GetAwaiter().GetResult();}catch(OperationCanceledException){stopped=true;}
                Assert(stopped && sent==5,"cancel request, no retry");
            }
        }
    }

    private static void CheckMicrophone()
    {
        using(var mic=new Microphone()) {mic.Dispose();}
        Console.WriteLine("PASS microphone open and release only");
    }

    private static async Task<bool> Wait(Func<bool> ready, int limit)
    {
        var timer=Stopwatch.StartNew();
        while(timer.ElapsedMilliseconds<limit)
        {
            if(ready()) return true;
            await Task.Delay(25);
        }
        return ready();
    }

    private static string Foreground(WritingPad pad, Indicator indicator)
    {
        var current=Desktop.GetForegroundWindow();
        if (current==IntPtr.Zero) return "none";
        if (current==pad.Handle) return pad.Editor.Focused ? "pad editor" : "pad other control";
        if (indicator.IsHandleCreated && current==indicator.Handle) return "indicator";
        return Control.FromHandle(current)!=null ? "other test window" : "unrelated window";
    }

    private static async Task Hold(Dictation session, WritingPad pad)
    {
        Assert(await Wait(()=>pad.Editor.Focused && Desktop.GetForegroundWindow()==pad.Handle,1500),"only the dedicated pad has focus");
        int previous=opened;
        session.Tick(false,false,false);
        session.Tick(true,false,false);
        Assert(await Wait(delegate {session.Tick(true,false,false);return opened==previous+1;},2100),"long hold starts synthetic source");
        await Task.Delay(300);
        session.Tick(true,false,false);
        Assert(pad.Editor.Focused && Desktop.GetForegroundWindow()==pad.Handle,"recording indicator does not take focus");
    }

    private static async Task RunPad(WritingPad pad, Indicator indicator, string mode)
    {
        pad.Activate();
        pad.Editor.Focus();
        var stable = Stopwatch.StartNew();
        Console.WriteLine("Waiting for stable focus on the test pad only");
        bool ready = await Wait(delegate {
            if(pad.IsDisposed || !pad.Editor.Focused || Desktop.GetForegroundWindow()!=pad.Handle || Desktop.Focus(pad.Handle)!=pad.Editor.Handle)
                stable.Restart();
            return stable.ElapsedMilliseconds >= 350;
        },45000);
        Assert(ready,"dedicated editor ready");
        if (mode != "guards")
        {
            await CheckInsert(pad, indicator, mode == "live");
            return;
        }
        var target=Desktop.Capture();
        bool confirmed=target!=null && await Wait(()=>target.Ready,2000) && target.Editable;
        if (!confirmed)
        {
            Console.WriteLine("target="+(target!=null)+" focus matches="+(Desktop.Focus(pad.Handle)==pad.Editor.Handle));
            await Task.Run(delegate {
                try
                {
                    var element=AutomationElement.FocusedElement;
                    if(element==null){Console.WriteLine("No UIA focus");return;}
                    var properties=element.Current;
                    Console.WriteLine("type={0} focused={1} enabled={2} password={3} id-length={4}",properties.ControlType.ProgrammaticName,properties.HasKeyboardFocus,properties.IsEnabled,properties.IsPassword,element.GetRuntimeId().Length);
                    object pattern;
                    Console.WriteLine(element.TryGetCurrentPattern(ValuePattern.Pattern,out pattern)?"ValuePattern read-only="+((ValuePattern)pattern).Current.IsReadOnly:"no ValuePattern");
                    if(element.TryGetCurrentPattern(TextPattern.Pattern,out pattern))
                    {
                        var text=(TextPattern)pattern;
                        Console.WriteLine("TextPattern document read-only="+text.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute));
                        foreach(var selection in text.GetSelection())
                            Console.WriteLine("Selection read-only="+selection.GetAttributeValue(TextPattern.IsReadOnlyAttribute));
                    }
                }
                catch(Exception error){Console.WriteLine(error.GetBaseException().GetType().Name+": "+error.GetBaseException().Message);}
            });
        }
        Assert(confirmed,"UI Automation editable identity");
        pad.SelectKey.Focus();
        Assert(!target.SameWindow && !await target.TryInsertAsync("blocked",CancellationToken.None),"changed field prevents insertion");
        pad.Editor.Focus();
        pad.Editor.ReadOnly=true;
        await Task.Delay(130);
        var readOnly=Desktop.Capture();
        Assert(readOnly==null || (await Wait(()=>readOnly.Ready,2000) && !readOnly.Editable),"read-only field rejected");
        pad.Editor.ReadOnly=false;
        using(var secret=new TextBox{UseSystemPasswordChar=true,Location=new Point(32,95)})
        {
            pad.Controls.Add(secret); secret.BringToFront(); secret.Focus(); await Task.Delay(110);
            var password=Desktop.Capture();
            Assert(secret.Focused && (password==null || (await Wait(()=>password.Ready,2000) && !password.Editable)),"password field rejected");
        }
        Assert(Desktop.GetForegroundWindow()==pad.Handle && pad.Editor.Focus(),"focus restored after removing the test password field");
        await Task.Delay(130);
        int paints=0;
        indicator.Paint+=delegate { paints++; };
        Assert(Desktop.GetForegroundWindow()==pad.Handle && pad.Editor.Focused,"test editor still focused after field checks");
        indicator.Present("正在确认输入框…",false,false);
        await Task.Delay(200);
        Assert(indicator.Presented && Desktop.GetForegroundWindow()==pad.Handle && pad.Editor.Focused,"showing the indicator preserves focus");
        Assert(paints>0,"indicator rendered on screen");
        indicator.Dismiss();
        Assert(!indicator.Presented && Desktop.GetForegroundWindow()==pad.Handle && pad.Editor.Focused,"hiding the indicator preserves focus");
        using(var session=new Dictation(new Magpie(new Simulated()),()=>new Fixture(),indicator))
        {
            await Hold(session,pad);
            session.Tick(true,true,true);session.Tick(false,false,false);
            Assert(closed==1 && finished==0 && indicator.Presented,"Escape releases recorder without upload and shows cancellation");
            await Hold(session,pad);
            pad.SelectKey.Focus(); session.Tick(false,false,false);
            Assert(closed==2 && finished==0 && sent==0 && pad.Editor.TextLength==0,"change of focus cancels before post");
        }
    }

    private static async Task CheckInsert(WritingPad pad, Indicator indicator, bool live)
    {
        int enters=0;
        pad.Editor.KeyDown+=delegate(object sender,KeyEventArgs args){if(args.KeyCode==Keys.Enter) enters++;};
        using(var session=new Dictation(live ? new Magpie():new Magpie(new Simulated()),()=>new Fixture(),indicator))
        {
            string copied = null;
            session.Smart = !live;
            session.CopyText = text => copied = text;
            await Hold(session,pad);
            if(Desktop.GetForegroundWindow()!=pad.Handle || !pad.Editor.Focused)throw new Exception("lost focus before release");
            session.Tick(false,false,false);
            Assert(opened==1 && closed==1 && finished==1,"only one completed recording");
            bool received=await Wait(()=>{session.Tick(false,false,false);return pad.Editor.TextLength>0;},live?39000:4000);
            await Task.Delay(240);
            Assert(received && enters==0,"Unicode inserted without Enter");
            if (!live) {
                Assert(copied == null, "smart editable field leaves clipboard alone");
                Assert(pad.SelectKey.Focus(), "focus non-editor in sandbox");
                session.Tick(false,false,false);
                Assert(await Wait(delegate { session.Tick(true,false,false); return opened==2; },2200), "smart fallback permits synthetic recording");
                session.Tick(false,false,false);
                Assert(await Wait(()=>copied=="试写 中文 OK",3000) && sent==2 && enters==0, "smart fallback copies without typing");
            }
            string expected=live?sentence:"试写 中文 OK";
            Assert(System.Text.RegularExpressions.Regex.Replace(pad.Editor.Text,"[，。,. ]","")==System.Text.RegularExpressions.Regex.Replace(expected,"[，。,. ]",""),live?"real Magpie exact words in sandbox editor":"mock exact output in sandbox editor");
        }
    }

    private static int RunTray()
    {
        Keys held = Keys.None;
        int polls = 0;
        bool exitRequested = false;
        WritingPad pad = null;
        var session = new Dictation(new Magpie(new Simulated()), () => new Fixture(), new Indicator());
        using (var tray = new Tray(false, session, delegate(Keys key) {
            polls++;
            return key==held && pad!=null && !pad.IsDisposed && pad.Editor.Focused && Desktop.GetForegroundWindow()==pad.Handle;
        }))
        {
            tray.ThreadExit += delegate { exitRequested = true; };
            tray.OpenPad();
            pad = tray.Pad;
            pad.Text = "MagpieTalk · 托盘测试（只用合成语音）";
            pad.BeginInvoke(new Action(async delegate {
                try
                {
                    var keys = (ToolStripMenuItem)tray.Menu.Items[1];
                    var pause = (ToolStripMenuItem)tray.Menu.Items[2];
                    var primary = (ToolStripMenuItem)keys.DropDownItems[0];
                    var alternate = (ToolStripMenuItem)keys.DropDownItems[1];
                    Assert(primary.Checked && !alternate.Checked && pad.Visible, "default tray shortcut is right Ctrl");
                    Assert(session.Terminal && !session.CopyOnly && pad.Output.SelectedIndex == 0,"automatic terminal output by default");
                    foreach (string letter in new[] { "U", "Y" })
                        Assert(pad.SelectKey.Enabled && WritingPad.ParseKey(letter).ToString()==letter,"custom key "+letter);
                    alternate.PerformClick();
                    Assert(!primary.Checked && alternate.Checked && pad.SelectKey.Text == "F8", "swap shortcut to F8 from tray");
                    Assert(await Wait(()=>polls>0,1000), "tray polls the configured shortcut");
                    pause.PerformClick();
                    int pausedPolls = polls;
                    held = Keys.F8;
                    await Task.Delay(410);
                    Assert(pause.Checked && polls==pausedPolls && opened==0 && sent==0, "pause stops key polling");
                    held = Keys.None;
                    pause.PerformClick();
                    Assert(!pause.Checked && await Wait(()=>polls>pausedPolls,1000), "resume restarts polling");
                    pad.Activate();
                    pad.Editor.Focus();
                    Assert(await Wait(()=>pad.Editor.Focused && Desktop.GetForegroundWindow()==pad.Handle && Desktop.Focus(pad.Handle)==pad.Editor.Handle,30000), "tray test has its own editor in foreground");
                    held = Keys.F8;
                    Assert(await Wait(()=>opened==1,2100), "timer holds F8 to begin capture");
                    pause.PerformClick();
                    Assert(closed==1 && finished==0 && sent==0, "pausing cancels capture before posting");
                    held = Keys.None;
                    primary.PerformClick();
                    pause.PerformClick();
                    await Task.Delay(100);
                    Assert(primary.Checked && pad.Editor.Focused && Desktop.GetForegroundWindow()==pad.Handle, "restore right Ctrl from tray");
                    held = Keys.RControlKey;
                    Assert(await Wait(()=>opened==2,2100), "timer holds right Ctrl to begin capture");
                    held = Keys.None;
                    Assert(await Wait(()=>pad.Editor.Text=="试写 中文 OK",3000) && closed==2 && finished==1 && sent==1, "release fills only the test pad exactly once");
                    pad.Close();
                    Assert(pad.IsDisposed && !exitRequested, "closing pad keeps tray running");
                    tray.Menu.Items[0].PerformClick();
                    Assert(tray.Pad.Visible && tray.Pad!=pad && tray.Pad.Editor.TextLength==0, "reopen a fresh pad from the tray");
                    status=0;
                }
                catch (Exception error) { Console.WriteLine("FAIL "+error.GetBaseException().Message); }
                finally { tray.Menu.Items[tray.Menu.Items.Count-1].PerformClick(); }
            }));
            Application.Run(tray);
        }
        Assert(exitRequested && closed==opened,"tray exits and releases all recorders");
        return status;
    }

    private const string RichSample = "中文试写 Magpie 123";

    private static int RunRichEditor()
    {
        using (var window = new Form { Text = "MagpieTalk · 跨进程回填测试", Width = 520, Height = 160 })
        using (var editor = new RichTextBox { Dock = DockStyle.Fill, Text = "左边右边", DetectUrls = false })
        using (var timeout = new System.Windows.Forms.Timer { Interval = 18000 })
        {
            window.Controls.Add(editor);
            int enterCount = 0;
            editor.KeyDown += delegate(object sender, KeyEventArgs args) { if (args.KeyCode == Keys.Enter) enterCount++; };
            editor.TextChanged += delegate {
                if (editor.Text == "左边" + RichSample + "右边")
                {
                    timeout.Stop();
                    timeout.Interval = 200;
                    timeout.Start();
                }
            };
            timeout.Tick += delegate {
                timeout.Stop();
                status = editor.Text == "左边" + RichSample + "右边" && editor.SelectionLength == 0 &&
                    editor.SelectionStart == 2 + RichSample.Length && enterCount == 0 ? 0 : 1;
                window.Close();
            };
            window.Shown += delegate {
                window.Activate();
                editor.Focus();
                editor.Select(2, 0);
                timeout.Start();
                Console.WriteLine(editor.Handle.ToInt64());
            };
            Application.Run(window);
            return status;
        }
    }

    private static async Task<int> CheckRichEditor()
    {
        var start = new ProcessStartInfo(Application.ExecutablePath, "--rich-editor") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        using (var child = Process.Start(start))
        {
            var ready = child.StandardOutput.ReadLineAsync();
            if (await Task.WhenAny(ready, Task.Delay(5000)) != ready) throw new Exception("editor launch timeout");
            var field = new IntPtr(long.Parse(await ready));
            Assert(field != IntPtr.Zero && await Wait(delegate {
                child.Refresh();
                return !child.HasExited && Desktop.Focus(child.MainWindowHandle) == field;
            }, 12000), "separate process has focus in its own rich editor");
            var target = Desktop.Capture();
            Assert(target != null && target.Window == child.MainWindowHandle && Desktop.Focus(target.Window) == field &&
                await Wait(() => target.Ready, 2000) && target.Editable, "rich editor is writable");
            Assert(!child.HasExited && Desktop.Focus(target.Window) == field &&
                await target.TryInsertAsync(RichSample, CancellationToken.None), "sent only synthetic text to test editor");
            Assert(child.WaitForExit(4000) && child.ExitCode == 0, "cross-process text preserves prefix, suffix and caret; no Enter");
            return 0;
        }
    }

    private static int CheckStatus()
    {
        Assert(Tray.StatusIndex(null,false)==0,"checking");
        Assert(Tray.StatusIndex(true,false)==1,"online");
        Assert(Tray.StatusIndex(false,true)==2,"offline takes priority");
        Assert(Tray.StatusIndex(true,true)==3,"failed transcription persists while connected");
        using (var tray = new Tray(false, new Dictation(new Magpie(), () => new Fixture(), new Indicator()), key => false))
        {
            tray.OpenPad();
            var pad = tray.Pad;
            pad.BeginInvoke(new Action(async delegate {
                try {
                    pad.Connection.PerformClick();
                    Assert(await Wait(()=>pad.Connection.Text.Contains("已连接"),5500),"manual local connection check");
                    Assert(pad.Model.Text.Contains(Magpie.SpeechModel()) && !pad.Model.Text.Contains("未读取"),"configured speech model");
                    Assert(tray.Menu.Items[5].Text.Contains("已连接"),"tray matches window");
                    status=0;
                } catch (Exception error) { Console.WriteLine("FAIL "+error.Message); }
                finally { tray.ExitThread(); }
            }));
            Application.Run(tray);
        }
        return status;
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length == 1 && args[0] == "status") return CheckStatus();
            if (args.Length == 1 && args[0] == "--rich-editor") return RunRichEditor();
            if (args.Length == 1 && args[0] == "rich") return CheckRichEditor().GetAwaiter().GetResult();
            if (args.Length == 0) args = new[] { "software" };
            if (args.Length != 1) return 2;
            if (args[0] == "live")
            {
                Console.WriteLine("This sends synthetic speech to Magpie and may incur charges.");
                Console.WriteLine("Enter the configured speech model ID to proceed, or leave blank to cancel.");
                string expected = Console.ReadLine();
                if (string.IsNullOrWhiteSpace(expected) || expected == "未读取到配置" || expected != Magpie.SpeechModel())
                    throw new InvalidOperationException("Live test cancelled or model mismatch.");
                speech = MakeAudio();
            }
            else speech = TestSignal();
            if(args[0]=="offline"){Checks();CheckMicrophone();return 0;}
            if(args[0]=="software"){Checks();return 0;}
            if(args[0]=="tray")return RunTray();
            if (args[0]!="guards" && args[0]!="mock" && args[0]!="live") return 2;
            using(var icon=Indicator.AppIcon())
            using(var indicator=new Indicator())
            using(var pad=new WritingPad(icon))
            {
                pad.UpdateKey("右 Ctrl",false);
                pad.Text="MagpieTalk · 点击试写框开始自动测试（只用合成语音）";
                pad.Deactivate+=delegate {Console.WriteLine("Test pad deactivated: "+Foreground(pad,indicator));};
                pad.Shown+=async delegate {
                    try {await RunPad(pad,indicator,args[0]); status=0;}
                    catch(Exception error){Console.WriteLine("FAIL "+error.GetBaseException().Message+" foreground="+Foreground(pad,indicator));}
                    finally {pad.Close();}
                };
                Application.Run(pad);
            }
            return status;
        }
        catch(Exception error) {Console.WriteLine("FAIL "+error.GetBaseException());return 1;}
    }
}
