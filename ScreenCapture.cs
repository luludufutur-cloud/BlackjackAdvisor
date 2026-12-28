using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;

namespace BlackjackAdvisor;

// Etape 1 de la lecture d'ecran : verifier que le plugin peut capturer la fenetre du jeu.
// Capture via GDI (aucun acces a la memoire du jeu, aucun risque de plantage), enregistre en BMP.
public sealed partial class Plugin
{
    private string _capStatus = "";
    private bool _capBusy;

    [StructLayout(LayoutKind.Sequential)] private struct CapRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct CapPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CapBmpHeader
    {
        public uint Size; public int Width; public int Height; public ushort Planes; public ushort BitCount;
        public uint Compression; public uint SizeImage; public int XPels; public int YPels; public uint ClrUsed; public uint ClrImportant;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out CapRect r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref CapPoint p);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr bmp, uint start, uint lines, byte[] bits, ref CapBmpHeader info, uint usage);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);

    // Capture la zone client de la fenetre du jeu. Retourne un message de resultat.
    private string CaptureGameWindow(string path)
    {
        var hwnd = Process.GetCurrentProcess().MainWindowHandle;
        if (hwnd == IntPtr.Zero) return "Fenetre du jeu introuvable.";
        if (!GetClientRect(hwnd, out var rc)) return "GetClientRect a echoue.";
        int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
        if (w <= 0 || h <= 0) return $"Taille invalide ({w}x{h}).";
        var org = new CapPoint { X = 0, Y = 0 };
        ClientToScreen(hwnd, ref org);

        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(mem, bmp);
        try
        {
            // SRCCOPY | CAPTUREBLT : inclut les fenetres superposees
            if (!BitBlt(mem, 0, 0, w, h, screen, org.X, org.Y, 0x00CC0020 | 0x40000000)) return "BitBlt a echoue.";
            var hdr = new CapBmpHeader { Size = (uint)Marshal.SizeOf<CapBmpHeader>(), Width = w, Height = -h, Planes = 1, BitCount = 32 };
            var pixels = new byte[w * h * 4];
            if (GetDIBits(mem, bmp, 0, (uint)h, pixels, ref hdr, 0) == 0) return "GetDIBits a echoue.";

            // Fichier BMP 32 bits (haut vers bas)
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
            using var bw = new BinaryWriter(fs);
            bw.Write((byte)'B'); bw.Write((byte)'M');
            bw.Write(14 + 40 + pixels.Length); bw.Write(0); bw.Write(14 + 40);
            bw.Write(40); bw.Write(w); bw.Write(-h); bw.Write((short)1); bw.Write((short)32);
            bw.Write(0); bw.Write(pixels.Length); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
            bw.Write(pixels);

            // Verifie que l'image n'est pas toute noire
            long sum = 0; var step = Math.Max(1, pixels.Length / 4 / 5000);
            for (var i = 0; i < pixels.Length; i += 4 * step) sum += pixels[i] + pixels[i + 1] + pixels[i + 2];
            return $"OK {w}x{h} - {(sum == 0 ? "ATTENTION : image toute noire" : "image non vide")} - {path}";
        }
        finally
        {
            SelectObject(mem, old); DeleteObject(bmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private void StartCaptureTest(int delaySeconds, int count, int intervalSeconds = 4)
    {
        if (_capBusy) return;
        _capBusy = true;
        var wasVisible = _toolsVisible;
        _toolsVisible = false;   // pour ne pas masquer la table sur la capture
        _capStatus = L($"Capture dans {delaySeconds} s...", $"Capturing in {delaySeconds} s...");
        var dir = Path.Combine(PluginInterface.GetPluginConfigDirectory(), "captures");
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delaySeconds * 1000);
                string last = "";
                for (var i = 0; i < count; i++)
                {
                    last = CaptureGameWindow(Path.Combine(dir, $"cap_{DateTime.Now:HHmmss}_{i + 1}.bmp"));
                    if (!last.StartsWith("OK")) break;
                    if (i < count - 1) await Task.Delay(intervalSeconds * 1000);
                }
                _capStatus = last;
            }
            catch (Exception e) { Log.Error(e, "[BlackjackAdvisor] Capture"); _capStatus = "Erreur : " + e.Message; }
            finally { _capBusy = false; _toolsVisible = wasVisible; }
        });
    }

    private void DrawScreenTab()
    {
        ImGui.TextWrapped(L("Test de lecture d'ecran. Ouvre la table de blackjack, puis clique : le plugin cache cette fenetre, attend, et prend des captures du jeu (une toutes les 4 s) dans son dossier de config. Je les lis ensuite pour regler la reconnaissance des cartes.",
                            "Screen reading test. Open the blackjack table, then click: the plugin hides this window, waits, and takes game captures (one every 4 s) in its config folder. I then read them to tune card recognition."));
        if (_capBusy) ImGui.BeginDisabled();
        if (ImGui.Button(L("Capturer dans 5 s (1 image)", "Capture in 5 s (1 image)") + "##cap1")) StartCaptureTest(5, 1);
        ImGui.SameLine();
        if (ImGui.Button(L("Capturer dans 5 s (4 images)", "Capture in 5 s (4 images)") + "##cap4")) StartCaptureTest(5, 4);
        if (ImGui.Button(L("Session : 30 images, 1 toutes les 6 s (3 min)", "Session: 30 images, one every 6 s (3 min)") + "##cap30")) StartCaptureTest(5, 30, 6);
        if (_capBusy) ImGui.EndDisabled();
        ImGui.TextDisabled(L("Pendant la session, joue normalement (poker ou blackjack). Chaque image pese ~8 Mo.", "During the session, play normally (poker or blackjack). Each image is ~8 MB."));
        if (_capStatus.Length > 0) ImGui.TextWrapped(_capStatus);
    }
}
