using System.Media;
using System.Reflection;
using System.Runtime.InteropServices;

namespace FeigeWorkbench;

/// <summary>
/// 声音提醒：
/// 1) 新买家消息：内置双音清脆提示音（内存生成 PCM WAV，走应用标准音频通道，不受 Windows “无声音”主题影响）；
/// 2) 店铺掉线 / 登录过期：调用 Windows 原生 SAPI 中文语音播报「你有店铺掉线了，请重新登录」，
///    精简版系统缺失中文语音包时自动降级为醒目双连警示音，绝不抛异常。
/// </summary>
internal static class AlertSound
{
    private const long MinIntervalMs = 350;
    private static readonly byte[] WavBytes = BuildChimeWav();
    private static readonly byte[] OfflineFallbackWavBytes = BuildOfflineBeepWav();
    private static readonly object Sync = new();
    private static SoundPlayer? cachedPlayer;
    private static long lastPlayedTick = -MinIntervalMs;
    private static int speakingOffline;

    public static void Play()
    {
        lock (Sync)
        {
            var now = Environment.TickCount64;
            if (now - lastPlayedTick < MinIntervalMs) return;
            lastPlayedTick = now;

            try
            {
                if (cachedPlayer == null)
                {
                    // 常驻内存流预加载一次，消除多条消息同时到达时反复释放流造成的破音与吞音
                    var stream = new MemoryStream(WavBytes, writable: false);
                    cachedPlayer = new SoundPlayer(stream);
                    cachedPlayer.Load();
                }
                cachedPlayer.Play();
            }
            catch (Exception)
            {
                cachedPlayer = null;
                try { SystemSounds.Asterisk.Play(); } catch (Exception) { }
            }
        }
    }

    /// <summary>在后台线程播报店铺掉线语音提醒（不阻塞界面，防重叠播报）。</summary>
    public static void PlayOfflineAlert(bool hasLoginExpired)
    {
        var text = hasLoginExpired
            ? "你有店铺掉线了，请重新登录"
            : "你有店铺掉线了，请检查网络或重新登录";
        PlayVoicePrompt(text);
    }

    public static void PlayVoicePrompt(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (Interlocked.CompareExchange(ref speakingOffline, 1, 0) != 0) return;

        var thread = new Thread(() =>
        {
            try
            {
                if (!TrySpeakViaSapi(text))
                    PlayOfflineFallbackTone();
            }
            catch (Exception)
            {
                PlayOfflineFallbackTone();
            }
            finally
            {
                Interlocked.Exchange(ref speakingOffline, 0);
            }
        })
        {
            IsBackground = true,
            Name = "OfflineVoiceAlert",
        };
        try { thread.SetApartmentState(ApartmentState.STA); } catch (Exception) { }
        thread.Start();
    }

    private static bool TrySpeakViaSapi(string text)
    {
        object? voice = null;
        object? voices = null;
        object? zhVoice = null;
        try
        {
            var sapiType = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (sapiType == null) return false;
            voice = Activator.CreateInstance(sapiType);
            if (voice == null) return false;

            // 显式选择中文语音包（优先简体 804，其次繁体 404），避免英文默认语音读不出中文
            voices = sapiType.InvokeMember("GetVoices", BindingFlags.InvokeMethod, null, voice, ["Language=804"]);
            var count = voices?.GetType().InvokeMember("Count", BindingFlags.GetProperty, null, voices, null) as int? ?? 0;
            if (count <= 0)
            {
                ReleaseCom(voices);
                voices = sapiType.InvokeMember("GetVoices", BindingFlags.InvokeMethod, null, voice, ["Language=404"]);
                count = voices?.GetType().InvokeMember("Count", BindingFlags.GetProperty, null, voices, null) as int? ?? 0;
            }
            if (voices == null || count <= 0) return false;

            zhVoice = voices.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, voices, [0]);
            if (zhVoice != null)
            {
                sapiType.InvokeMember("Voice", BindingFlags.PutRefDispProperty, null, voice, [zhVoice]);
            }

            sapiType.InvokeMember("Volume", BindingFlags.SetProperty, null, voice, [100]);
            sapiType.InvokeMember("Rate", BindingFlags.SetProperty, null, voice, [0]);
            // flags = 0 (SVSFDefault)：在当前后台 STA 线程同步播报完毕后再释放 COM 对象
            sapiType.InvokeMember("Speak", BindingFlags.InvokeMethod, null, voice, [text, 0]);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            ReleaseCom(zhVoice);
            ReleaseCom(voices);
            ReleaseCom(voice);
        }
    }

    private static void ReleaseCom(object? comObj)
    {
        if (comObj != null && Marshal.IsComObject(comObj))
        {
            try { Marshal.FinalReleaseComObject(comObj); } catch (Exception) { }
        }
    }

    private static void PlayOfflineFallbackTone()
    {
        try
        {
            using var stream = new MemoryStream(OfflineFallbackWavBytes, writable: false);
            using var player = new SoundPlayer(stream);
            player.PlaySync();
        }
        catch (Exception)
        {
            try { SystemSounds.Exclamation.Play(); } catch (Exception) { }
        }
    }

    private static byte[] BuildChimeWav()
    {
        const int sampleRate = 44100;
        const double durationSec = 0.24;
        var samples = (int)(sampleRate * durationSec);
        using var ms = new MemoryStream(44 + samples * 2);
        using var bw = new BinaryWriter(ms);
        WriteWavHeader(bw, sampleRate, samples);

        var split = (int)(sampleRate * 0.10);
        for (var i = 0; i < samples; i++)
        {
            var second = i >= split;
            var localIdx = second ? i - split : i;
            var localLen = second ? samples - split : split;
            var freq = second ? 1174.66 : 880.0; // A5 -> D6 清脆双音
            var t = (double)localIdx / sampleRate;
            var attack = Math.Min(1.0, localIdx / (sampleRate * 0.006));
            var decay = Math.Exp(-4.5 * localIdx / localLen);
            var wave = Math.Sin(2 * Math.PI * freq * t) + 0.25 * Math.Sin(4 * Math.PI * freq * t);
            var sample = (short)Math.Clamp(wave * attack * decay * 9500, short.MinValue, short.MaxValue);
            bw.Write(sample);
        }
        return ms.ToArray();
    }

    /// <summary>与新消息明显区分的掉线双连警示音（784Hz -> 587Hz 重复两拍），供精简版无 TTS 系统兜底。</summary>
    private static byte[] BuildOfflineBeepWav()
    {
        const int sampleRate = 44100;
        const double durationSec = 0.56;
        var samples = (int)(sampleRate * durationSec);
        using var ms = new MemoryStream(44 + samples * 2);
        using var bw = new BinaryWriter(ms);
        WriteWavHeader(bw, sampleRate, samples);

        // 4 个 0.14 秒音节：高-低 停顿 高-低
        var segLen = samples / 4;
        double[] freqs = [784.0, 587.33, 784.0, 587.33];
        for (var i = 0; i < samples; i++)
        {
            var seg = Math.Min(3, i / segLen);
            var localIdx = i - seg * segLen;
            var freq = freqs[seg];
            var t = (double)localIdx / sampleRate;
            var attack = Math.Min(1.0, localIdx / (sampleRate * 0.008));
            var decay = Math.Exp(-3.6 * localIdx / segLen);
            var wave = Math.Sin(2 * Math.PI * freq * t) + 0.2 * Math.Sin(3 * Math.PI * freq * t);
            var sample = (short)Math.Clamp(wave * attack * decay * 11500, short.MinValue, short.MaxValue);
            bw.Write(sample);
        }
        return ms.ToArray();
    }

    private static void WriteWavHeader(BinaryWriter bw, int sampleRate, int samples)
    {
        bw.Write("RIFF"u8);
        bw.Write(36 + samples * 2);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(samples * 2);
    }
}
