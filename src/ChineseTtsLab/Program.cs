using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

// Cloudflare Workers AI used to have a Chinese TTS model (@cf/myshell-ai/melotts).
// It was deprecated on 2026-11-20 and the catalog now lists only Deepgram Aura
// models (English / Spanish). This program checks three things against the
// live API: the deprecated model really is gone, what the English Aura models
// do when fed Traditional Chinese text, and what each request costs in Neurons
// (returned in the cf-ai-neurons response header).
// To judge the Chinese output without listening, the generated WAV is sent
// back through whisper-large-v3-turbo and the transcript is printed.
// Credentials come from environment variables; nothing real is hard-coded.

string accountId = Environment.GetEnvironmentVariable("ACCOUNT_ID") ?? "";
string token = Environment.GetEnvironmentVariable("CLOUDFLARE_API_TOKEN") ?? "";
if (accountId.Length == 0 || token.Length == 0)
{
    Console.WriteLine("FAIL env ACCOUNT_ID / CLOUDFLARE_API_TOKEN not set");
    return 1;
}

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
string baseUrl = $"https://api.cloudflare.com/client/v4/accounts/{accountId}/ai/run";

int pass = 0, fail = 0;
void Check(bool ok, string name, string detail)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name} {detail}");
    if (ok) pass++; else fail++;
}

async Task<(int Http, byte[] Body, string? Neurons, long Ms)> CallAsync(string model, object payload)
{
    var sw = Stopwatch.StartNew();
    using var content = new StringContent(
        JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
    using var resp = await http.PostAsync($"{baseUrl}/{model}", content);
    byte[] body = await resp.Content.ReadAsByteArrayAsync();
    sw.Stop();
    string? neurons = resp.Headers.TryGetValues("cf-ai-neurons", out var v)
        ? string.Join(",", v) : null;
    return ((int)resp.StatusCode, body, neurons, sw.ElapsedMilliseconds);
}

// WAV from Aura is 24 kHz 16-bit mono linear PCM; the data-chunk size in the
// header is a streaming placeholder, so duration comes from the byte count.
double WavSeconds(byte[] wav) => (wav.Length - 44) / (24000.0 * 2);
bool IsWav(byte[] b) => b.Length > 44
    && Encoding.ASCII.GetString(b, 0, 4) == "RIFF"
    && Encoding.ASCII.GetString(b, 8, 4) == "WAVE";

async Task<string> TranscribeAsync(byte[] wav, string language)
{
    var (httpStatus, body, neurons, ms) = await CallAsync(
        "@cf/openai/whisper-large-v3-turbo",
        new { audio = Convert.ToBase64String(wav), language, task = "transcribe" });
    if (httpStatus != 200) return $"<whisper http={httpStatus}>";
    using var doc = JsonDocument.Parse(body);
    string text = doc.RootElement.GetProperty("result").GetProperty("text").GetString() ?? "";
    Console.WriteLine($"  whisper neurons={neurons} elapsed_ms={ms} transcript=\"{text.Trim()}\"");
    return text.Trim();
}

Directory.CreateDirectory("out");

// 1. The old Chinese model: documented as deprecated 2026-11-20.
var melo = await CallAsync("@cf/myshell-ai/melotts",
    new { prompt = "你好，這是中文語音合成測試。", lang = "zh" });
string meloBody = Encoding.UTF8.GetString(melo.Body);
Console.WriteLine($"melotts-zh http={melo.Http} elapsed_ms={melo.Ms} body={meloBody}");
Check(melo.Http == 410 && meloBody.Contains("\"code\":5028"),
    "melotts-deprecated", $"http={melo.Http} code5028={meloBody.Contains("\"code\":5028")}");

// 2. Aura-2 English baseline, then the same model fed Traditional Chinese.
string enText = "Hello, this is a speech synthesis test from Taipei.";
string zhText = "你好，這是來自台北的中文語音合成測試。";

async Task<(byte[] Wav, double Neurons, double Seconds)> AuraAsync(
    string name, string model, string text, double neuronsPer1KChars)
{
    var r = await CallAsync(model, new
    {
        text,
        encoding = "linear16",
        container = "wav",
        sample_rate = 24000,
    });
    double neurons = double.TryParse(r.Neurons, out var n) ? n : -1;
    double seconds = IsWav(r.Body) ? WavSeconds(r.Body) : 0;
    Console.WriteLine(
        $"{name} model={model} chars={text.Length} http={r.Http} bytes={r.Body.Length} " +
        $"seconds={seconds:F2} sec_per_char={seconds / text.Length:F3} " +
        $"neurons={neurons:F2} elapsed_ms={r.Ms}");
    if (IsWav(r.Body)) await File.WriteAllBytesAsync($"out/{name}.wav", r.Body);
    double expected = text.Length * neuronsPer1KChars / 1000.0;
    Check(r.Http == 200 && IsWav(r.Body), $"{name}-audio",
        $"http={r.Http} wav={IsWav(r.Body)} seconds={seconds:F2}");
    Check(Math.Abs(neurons - expected) < 0.05, $"{name}-neurons",
        $"header={neurons:F2} chars*rate={expected:F2}");
    return (r.Body, neurons, seconds);
}

// Official rates (pricing page): aura-2-en 2727.27, aura-1 1363.64 Neurons/1k chars.
var en = await AuraAsync("aura2-en-en", "@cf/deepgram/aura-2-en", enText, 2727.27);
string enTranscript = await TranscribeAsync(en.Wav, "en");
Check(enTranscript.Contains("Taipei"), "aura2-en-en-transcript", $"\"{enTranscript}\"");

var zh2 = await AuraAsync("aura2-en-zh", "@cf/deepgram/aura-2-en", zhText, 2727.27);
string zh2Transcript = await TranscribeAsync(zh2.Wav, "zh");
bool zh2HasHan = zh2Transcript.Any(c => c is >= '\u4e00' and <= '\u9fff');
Check(zh2Transcript.Length > 0 && !zh2HasHan, "aura2-en-zh-romanized",
    $"transcript_has_han={zh2HasHan} sec_per_char={zh2.Seconds / zhText.Length:F3} " +
    $"vs_en={en.Seconds / enText.Length:F3}");

var zh1 = await AuraAsync("aura1-zh", "@cf/deepgram/aura-1", zhText, 1363.64);
string zh1Transcript = await TranscribeAsync(zh1.Wav, "zh");
Console.WriteLine($"aura1-zh transcript=\"{zh1Transcript}\"");

// What the daily free allocation (10,000 Neurons) buys at these rates.
Console.WriteLine(
    $"free_day aura-2-en_chars={Math.Floor(10_000 / 2.72727):N0} " +
    $"aura-1_chars={Math.Floor(10_000 / 1.36364):N0} " +
    $"melotts_audio_minutes_at_old_rate={Math.Floor(10_000 / 18.63):N0}");

Console.WriteLine($"summary pass={pass} fail={fail}");
return fail == 0 ? 0 : 1;
