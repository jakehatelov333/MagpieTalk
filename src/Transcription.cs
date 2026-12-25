using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace MagpieTalk
{
    internal static class Wave
    {
        internal const int Rate = 16000;
        internal const int BytesPerSecond = Rate * 2;
        internal const int LimitSeconds = 60;
        internal const int RecordingSeconds = 300;

        internal static int NextEnd(byte[] samples, int start)
        {
            int remaining = samples.Length - start;
            int limit = LimitSeconds * BytesPerSecond;
            if (remaining <= limit) return samples.Length;
            int parts = (remaining + limit - 1) / limit;
            int center = start + (remaining / parts & ~1);
            int best = center, lowest = int.MaxValue;
            int width = BytesPerSecond / 20;
            for (int offset = center - BytesPerSecond; offset <= Math.Min(center + BytesPerSecond, start + limit); offset += width)
            {
                int energy = 0;
                for (int index = offset - width / 2; index < offset + width / 2; index += 2)
                    energy += Math.Abs((int)BitConverter.ToInt16(samples, index));
                if (energy < lowest || (energy == lowest && Math.Abs(offset-center) < Math.Abs(best-center)))
                {
                    lowest = energy;
                    best = offset;
                }
            }
            return best;
        }

        internal static byte[] Encode(byte[] samples)
        {
            if (samples == null || samples.Length == 0 || samples.Length % 2 != 0 ||
                samples.Length > BytesPerSecond * LimitSeconds)
                throw new InvalidDataException("无效的录音长度");
            using (var stream = new MemoryStream(44 + samples.Length))
            using (var writer = new BinaryWriter(stream, Encoding.ASCII))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + samples.Length);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16);
                writer.Write((ushort)1);
                writer.Write((ushort)1);
                writer.Write(Rate);
                writer.Write(BytesPerSecond);
                writer.Write((ushort)2);
                writer.Write((ushort)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(samples.Length);
                writer.Write(samples);
                return stream.ToArray();
            }
        }

        internal static bool HasSignal(byte[] samples)
        {
            int audible = 0;
            for (int offset = 0; offset + 1 < samples.Length; offset += 2)
            {
                if (Math.Abs((int)BitConverter.ToInt16(samples, offset)) >= 32 && ++audible >= 80)
                    return true;
            }
            return false;
        }
    }

    internal sealed class Magpie : IDisposable
    {
        private readonly HttpClient http;
        private const string BaseUrl = "http://127.0.0.1:3425/";

        internal Magpie() : this(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }) { }

        internal Magpie(HttpMessageHandler handler)
        {
            http = new HttpClient(handler) {
                BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(35), MaxResponseContentBufferSize = 131072
            };
            http.DefaultRequestHeaders.ExpectContinue = false;
        }

        private static string Field(string json, string key)
        {
            var parsed = new JavaScriptSerializer().DeserializeObject(json) as System.Collections.Generic.IDictionary<string, object>;
            object value;
            return parsed != null && parsed.TryGetValue(key, out value) ? value as string : null;
        }

        internal static string SpeechModel()
        {
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "magpie", "settings.json");
                string model = Field(File.ReadAllText(path), "speechToText");
                if (!string.IsNullOrWhiteSpace(model)) return SingleLine(model);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return "未读取到配置";
        }

        internal async Task CheckAsync(CancellationToken token)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(3000);
                using (var response = await http.GetAsync("api/hello", timeout.Token).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode || Field(await response.Content.ReadAsStringAsync().ConfigureAwait(false), "name") != "magpie")
                        throw new InvalidDataException("本机 3425 端口未识别到 Magpie");
                }
            }
        }

        internal static string SingleLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var output = new StringBuilder(text.Length);
            bool space = false;
            foreach (char letter in text)
            {
                if (char.IsControl(letter) || letter == '\u2028' || letter == '\u2029')
                {
                    space = true;
                    continue;
                }
                if (space && output.Length > 0 && !char.IsWhiteSpace(letter)) output.Append(' ');
                space = false;
                output.Append(letter);
            }
            return output.ToString().Trim();
        }

        internal async Task<string> RecognizeRecording(byte[] samples, CancellationToken token, Action submitted, Action<int> progress, Action partial)
        {
            if (samples.Length <= Wave.BytesPerSecond * Wave.LimitSeconds) return await RecognizeAsync(samples, token, submitted);
            var results = new System.Collections.Generic.List<string>();
            int number = 0;
            Exception failure = null;
            for (int start = 0; start < samples.Length; )
            {
                token.ThrowIfCancellationRequested();
                int end = Wave.NextEnd(samples, start);
                byte[] segment = new byte[end-start];
                Buffer.BlockCopy(samples, start, segment, 0, segment.Length);
                start = end;
                try
                {
                    if (!Wave.HasSignal(segment)) continue;
                    progress(++number);
                    results.Add(await RecognizeAsync(segment, token, submitted));
                }
                catch (Exception error)
                {
                    token.ThrowIfCancellationRequested();
                    failure = error;
                    break;
                }
                finally { Array.Clear(segment, 0, segment.Length); }
            }
            if (results.Count == 0) throw failure ?? new InvalidDataException("声音太轻，未发送");
            if (failure != null) partial();
            return string.Join(" ", results);
        }

        internal async Task<string> RecognizeAsync(byte[] samples, CancellationToken token, Action submitted = null)
        {
            if (samples.Length < Wave.BytesPerSecond / 4 || !Wave.HasSignal(samples))
                throw new InvalidDataException("声音太短或太轻，未发送");
            await CheckAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            string boundary = "----MagpieTalk" + Guid.NewGuid().ToString("N");
            using (var form = new MultipartFormDataContent(boundary))
            {
                form.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);
                var audio = new ByteArrayContent(Wave.Encode(samples));
                audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                audio.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") {
                    Name = "\"file\"", FileName = "\"voice.wav\""
                };
                form.Add(audio);
                if (submitted != null) submitted();
                using (var response = await http.PostAsync("v1/audio/transcriptions", form, token).ConfigureAwait(false))
                {
                    if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                        throw new InvalidDataException("请检查 Magpie 的本机访问和语音账号");
                    if (!response.IsSuccessStatusCode)
                        throw new InvalidDataException("转写失败 HTTP " + (int)response.StatusCode + "，请检查 Magpie 语音设置");
                    string text = SingleLine(Field(await response.Content.ReadAsStringAsync().ConfigureAwait(false), "text"));
                    if (text.Length == 0) throw new InvalidDataException("没有识别到文字，请重试");
                    return text;
                }
            }
        }

        public void Dispose() { http.Dispose(); }
    }
}
