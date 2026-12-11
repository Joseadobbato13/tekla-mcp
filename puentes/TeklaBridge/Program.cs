// Puente de Tekla Structures: JSON por líneas en stdin/stdout.
//   {"id":1,"cmd":"estado","args":{}}  ->  {"id":1,"ok":true,"result":{...}}
// Este fichero no toca ningún tipo de Tekla: primero hay que enganchar el AssemblyResolve.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public class ErrorPuente : Exception { public ErrorPuente(string m) : base(m) { } }

public static class Programa
{
    public static string TeklaBin;

    static string BuscarBin()
    {
        var env = Environment.GetEnvironmentVariable("TEKLA_BIN");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env;
        foreach (var p in Process.GetProcessesByName("TeklaStructures"))
        {
            try { return Path.GetDirectoryName(p.MainModule.FileName); } catch { }
        }
        var raiz = @"C:\Program Files\Tekla Structures";
        if (Directory.Exists(raiz))
        {
            var d = Directory.GetDirectories(raiz).Where(x => File.Exists(Path.Combine(x, "bin", "TeklaStructures.exe"))).OrderByDescending(x => x).FirstOrDefault();
            if (d != null) return Path.Combine(d, "bin");
        }
        return null;
    }

    static Assembly Resolver(object o, ResolveEventArgs e)
    {
        if (TeklaBin == null) return null;
        var n = new AssemblyName(e.Name).Name + ".dll";
        foreach (var d in new[] { TeklaBin, Path.Combine(TeklaBin, "Net48Runtime") })
        {
            var p = Path.Combine(d, n);
            if (File.Exists(p)) return Assembly.LoadFrom(p);
        }
        return null;
    }

    public static int Main()
    {
        TeklaBin = BuscarBin();
        AppDomain.CurrentDomain.AssemblyResolve += Resolver;
        var salida = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var entrada = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        Console.SetOut(Console.Error);
        string linea;
        while ((linea = entrada.ReadLine()) != null)
        {
            if (linea.Trim().Length == 0) continue;
            var resp = new JObject();
            try
            {
                var req = JObject.Parse(linea);
                resp["id"] = req["id"];
                var cmd = (string)req["cmd"];
                var args = req["args"] as JObject ?? new JObject();
                if (cmd == "salir") break;
                resp["result"] = Despachar(cmd, args);
                resp["ok"] = true;
            }
            catch (Exception ex)
            {
                var e = ex;
                while ((e is TargetInvocationException || e is TypeInitializationException) && e.InnerException != null) e = e.InnerException;
                resp["ok"] = false;
                resp["error"] = e is ErrorPuente ? e.Message : e.GetType().Name + ": " + e.Message;
                if (!(e is ErrorPuente)) resp["traza"] = e.ToString();
            }
            salida.WriteLine(resp.ToString(Formatting.None));
        }
        return 0;
    }

    static JToken Despachar(string cmd, JObject args)
    {
        if (cmd == "ping") return new JObject { ["puente"] = "structures", ["version"] = "1.0", ["tekla_bin"] = TeklaBin };
        if (cmd == "captura") return Captura.Ventana(args);
        if (TeklaBin == null) throw new ErrorPuente("No encuentro Tekla Structures instalado (define TEKLA_BIN).");
        if (cmd == "eval") return Guiones.Ejecutar(args);
        var m = typeof(Comandos).GetMethod(cmd, BindingFlags.Public | BindingFlags.Static | BindingFlags.IgnoreCase);
        if (m == null) throw new ErrorPuente("Comando desconocido: " + cmd);
        return (JToken)m.Invoke(null, new object[] { args });
    }
}

/// <summary>Compila y ejecuta C# suelto contra la API de Tekla (csc de .NET SDK, ensamblado en memoria).</summary>
public static class Guiones
{
    const string Cabecera = @"using System; using System.IO; using System.Linq; using System.Collections; using System.Collections.Generic; using System.Text;
using Newtonsoft.Json.Linq;
using Tekla.Structures; using Tekla.Structures.Model; using Tekla.Structures.Geometry3d; using Tekla.Structures.Model.Operations; using Tekla.Structures.Catalogs;
using TSM = Tekla.Structures.Model; using T3D = Tekla.Structures.Geometry3d; using TSMUI = Tekla.Structures.Model.UI;
public static class Guion {
  public static StringBuilder _log = new StringBuilder();
  static void Print(object o) { _log.AppendLine(o == null ? ""null"" : o.ToString()); }
  public static object Run(Model model, JObject args) {
#line 1
";

    static string Csc()
    {
        var env = Environment.GetEnvironmentVariable("TEKLA_MCP_CSC");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        var sdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "sdk");
        if (Directory.Exists(sdk))
            foreach (var d in Directory.GetDirectories(sdk).OrderByDescending(x => x))
            {
                var p = Path.Combine(d, "Roslyn", "bincore", "csc.dll");
                if (File.Exists(p)) return p;
            }
        throw new ErrorPuente("No encuentro el compilador de C# (csc.dll del SDK de .NET). Instala el SDK de .NET o define TEKLA_MCP_CSC.");
    }

    public static JToken Ejecutar(JObject args)
    {
        var codigo = (string)args["code"];
        if (string.IsNullOrWhiteSpace(codigo)) throw new ErrorPuente("Falta «code».");
        var tmp = Path.Combine(Path.GetTempPath(), "tekla_mcp_guiones");
        Directory.CreateDirectory(tmp);
        var id = Guid.NewGuid().ToString("N");
        var cs = Path.Combine(tmp, id + ".cs");
        var dll = Path.Combine(tmp, id + ".dll");
        File.WriteAllText(cs, Cabecera + codigo + "\n#line hidden\n#pragma warning disable\n  return null; } }\n", new UTF8Encoding(false));
        var fw = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var refs = new List<string>();
        foreach (var n in new[] { "mscorlib.dll", "System.dll", "System.Core.dll", "System.Xml.dll", "System.Data.dll", "System.Drawing.dll", "System.Windows.Forms.dll", "netstandard.dll", "Microsoft.CSharp.dll" }) refs.Add(Path.Combine(fw, n));
        var bin = Programa.TeklaBin;
        foreach (var n in new[] { "Tekla.Structures.Model.dll", "Tekla.Structures.Datatype.dll", "Tekla.Structures.Catalogs.dll", "Tekla.Structures.Drawing.dll", "Tekla.Structures.Analysis.dll", "Tekla.Structures.Dialog.dll", @"Net48Runtime\Tekla.Structures.dll", @"Net48Runtime\Tekla.Structures.Plugins.dll" })
            if (File.Exists(Path.Combine(bin, n))) refs.Add(Path.Combine(bin, n));
        refs.Add(typeof(JObject).Assembly.Location);
        var sb = new StringBuilder("\"" + Csc() + "\" -nologo -noconfig -nostdlib -target:library -optimize- -debug- -nowarn:CS0162,CS1701,CS1702 -out:\"" + dll + "\"");
        foreach (var rf in refs) sb.Append(" -r:\"" + rf + "\"");
        sb.Append(" \"" + cs + "\"");
        var psi = new ProcessStartInfo("dotnet", sb.ToString()) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
        psi.EnvironmentVariables["DOTNET_CLI_UI_LANGUAGE"] = "en";
        string so;
        using (var p = Process.Start(psi))
        {
            so = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0 || !File.Exists(dll))
            {
                var errores = so.Split('\n').Where(l => l.Contains("error")).Select(l => l.Replace(cs, "").Trim()).Take(12);
                throw new ErrorPuente("No compila:\n" + string.Join("\n", errores));
            }
        }
        var asm = Assembly.Load(File.ReadAllBytes(dll));
        try { File.Delete(cs); File.Delete(dll); } catch { }
        var t = asm.GetType("Guion");
        var modelo = Comandos.Modelo();
        object r;
        try { r = t.GetMethod("Run").Invoke(null, new object[] { modelo, args }); }
        catch (TargetInvocationException tie) { throw new ErrorPuente("Error al ejecutar: " + tie.InnerException.GetType().Name + ": " + tie.InnerException.Message + "\n" + string.Join("\n", (tie.InnerException.StackTrace ?? "").Split('\n').Where(l => l.Contains("Guion")).Take(3))); }
        var log = t.GetField("_log").GetValue(null).ToString();
        JToken valor;
        if (r == null) valor = JValue.CreateNull();
        else if (r is JToken jt) valor = jt;
        else { try { valor = JToken.FromObject(r); } catch { valor = r.ToString(); } }
        if (log.Length == 0) return valor;
        return new JObject { ["valor"] = valor, ["salida"] = log };
    }
}

/// <summary>Captura la ventana principal de un proceso (PrintWindow) a PNG.</summary>
public static class Captura
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    public struct RECT { public int L, T, R, B; }

    public static JToken Ventana(JObject args)
    {
        var proceso = (string)args["proceso"] ?? "TeklaStructures";
        var ruta = (string)args["ruta"] ?? Path.Combine(Path.GetTempPath(), "tekla_mcp_" + proceso + "_" + DateTime.Now.ToString("HHmmss") + ".png");
        int anchoMax = (int?)args["ancho_max"] ?? 1600;
        var p = Process.GetProcessesByName(proceso).FirstOrDefault(x => x.MainWindowHandle != IntPtr.Zero);
        if (p == null) throw new ErrorPuente("No hay ninguna ventana del proceso " + proceso + ".");
        SetProcessDPIAware();
        var h = p.MainWindowHandle;
        if (IsIconic(h)) { ShowWindow(h, 4); System.Threading.Thread.Sleep(600); }
        GetWindowRect(h, out var r);
        int w = r.R - r.L, hh = r.B - r.T;
        if (w <= 0 || hh <= 0) throw new ErrorPuente("La ventana no tiene tamaño (¿minimizada?).");
        using (var bmp = new System.Drawing.Bitmap(w, hh))
        {
            // Las vistas 3D (OpenGL/DirectX) no salen con PrintWindow: se trae la ventana al frente y se copia de la pantalla.
            var metodo = (string)args["metodo"] ?? "pantalla";
            if (metodo == "pantalla")
            {
                var antes = GetForegroundWindow();
                if (antes != h)
                {
                    keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero); // Alt: permite cambiar el foco
                    SetForegroundWindow(h);
                    System.Threading.Thread.Sleep(900);
                    GetWindowRect(h, out r);
                }
                using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(r.L, r.T, 0, 0, new System.Drawing.Size(w, hh));
                if (antes != h && antes != IntPtr.Zero && (bool?)args["devolver_foco"] != false) SetForegroundWindow(antes);
            }
            else
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    var hdc = g.GetHdc();
                    PrintWindow(h, hdc, 2);
                    g.ReleaseHdc(hdc);
                }
            if (w > anchoMax)
            {
                int nh = hh * anchoMax / w;
                using (var peq = new System.Drawing.Bitmap(bmp, new System.Drawing.Size(anchoMax, nh))) peq.Save(ruta, System.Drawing.Imaging.ImageFormat.Png);
            }
            else bmp.Save(ruta, System.Drawing.Imaging.ImageFormat.Png);
        }
        return new JObject { ["ruta"] = ruta, ["titulo"] = p.MainWindowTitle };
    }
}
