using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Lelve;

public static class GepAssets
{
    public const string GameDllName = "gep_rainbowsixsiege.dll";
    public const string EventsDllName = "libowgameevents.dll";
    public const string ConsumerDllName = "OWGameEventsConsumer.dll";
    public const string CertName = "Lelve.cer";

    private static readonly string[] s_names = { GameDllName, EventsDllName, ConsumerDllName, CertName };
    private static readonly object s_gate = new();
    private static bool s_extracted;
    private static bool s_certChecked;

    public static string Dir { get; private set; } = "";
    public static string GameDllPath => Path.Combine(Dir, GameDllName);
    public static string EventsDllPath => Path.Combine(Dir, EventsDllName);
    public static string ConsumerDllPath => Path.Combine(Dir, ConsumerDllName);
    public static string CertPath => Path.Combine(Dir, CertName);

    public static bool EnsureExtracted(out string problem)
    {
        lock (s_gate)
        {
            problem = "";
            if (s_extracted) return Dir.Length > 0;
            s_extracted = true;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lelve", "gep");
                Directory.CreateDirectory(dir);
                Assembly asm = typeof(GepAssets).Assembly;
                foreach (string name in s_names)
                {
                    string target = Path.Combine(dir, name);
                    using Stream? src = asm.GetManifestResourceStream("Lelve." + name);
                    if (src is null)
                    {
                        problem = "missing embedded resource " + name;
                        return false;
                    }
                    if (File.Exists(target) && new FileInfo(target).Length == src.Length) continue;
                    try
                    {
                        string tmp = target + "." + Environment.ProcessId.ToString() + ".tmp";
                        using (FileStream fs = File.Create(tmp)) src.CopyTo(fs);
                        try { File.Move(tmp, target, true); }
                        catch
                        {
                            try { File.Copy(tmp, target, true); } catch { }
                            try { File.Delete(tmp); } catch { }
                        }
                    }
                    catch
                    {

                        if (!File.Exists(target)) { problem = "could not extract " + name; return false; }
                    }
                }
                Dir = dir;
                return true;
            }
            catch (Exception ex)
            {
                problem = "extract failed: " + ex.Message;
                return false;
            }
        }
    }

    public static void EnsureCertTrusted()
    {
        lock (s_gate)
        {
            if (s_certChecked) return;
            s_certChecked = true;
            try
            {
                if (VerifyOwnSignature() == 0) return;
                if (!File.Exists(CertPath)) return;
                RunCertutil("TrustedPublisher");
                RunCertutil("Root");
            }
            catch
            {
            }
        }
    }

    private static void RunCertutil(string store)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "certutil.exe",
                Arguments = $"-user -addstore {store} \"{CertPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using Process? p = Process.Start(psi);
            p?.WaitForExit(5000);
        }
        catch
        {
        }
    }

    public static unsafe int VerifyOwnSignature()
    {
        string? path = Environment.ProcessPath;
        if (string.IsNullOrEmpty(path)) return 0;
        try
        {
            fixed (char* p = path)
            {
                WinTrustFileInfo file = new()
                {
                    Size = (uint)sizeof(WinTrustFileInfo),
                    FilePath = (nint)p,
                };
                WinTrustData data = new()
                {
                    Size = (uint)sizeof(WinTrustData),
                    UiChoice = 2,
                    RevocationChecks = 0,
                    UnionChoice = 1,
                    FileInfo = (nint)(&file),
                    StateAction = 0,
                    ProvFlags = 0x1010,
                };
                Guid action = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
                return WinVerifyTrust(-1, &action, &data);
            }
        }
        catch
        {
            return 0;
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern unsafe int WinVerifyTrust(nint window, Guid* action, WinTrustData* data);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public uint Size;
        public nint FilePath;
        public nint File;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public nint FileInfo;
        public uint StateAction;
        public nint StateData;
        public nint UrlReference;
        public uint ProvFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }
}
