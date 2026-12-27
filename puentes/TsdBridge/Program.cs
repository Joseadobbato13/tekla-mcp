// Puente TSD: JSON por líneas en stdin/stdout. {"id":1,"cmd":"eval","args":{"code":"..."}}
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TSD.API.Remoting;
using TSD.API.Remoting.Document;

public class Globales
{
    public IApplication App;
    public IDocument Doc;
    public TSD.API.Remoting.Structure.IModel Model;
    public CancellationToken ct;
    public JsonObject args;
    public StringBuilder log = new StringBuilder();
    public void Print(object o) => log.AppendLine(o?.ToString());
}

public static class Programa
{
    static IApplication _app;
    static TextWriter _salida;
    static readonly ScriptOptions _opts = ScriptOptions.Default
        .AddReferences(typeof(IApplication).Assembly, typeof(Enumerable).Assembly, typeof(JsonObject).Assembly, typeof(Globales).Assembly)
        .AddImports("System", "System.Linq", "System.Collections.Generic", "System.Threading", "System.Threading.Tasks", "System.Text.Json.Nodes",
            "TSD.API.Remoting", "TSD.API.Remoting.Common", "TSD.API.Remoting.Common.Properties", "TSD.API.Remoting.Document", "TSD.API.Remoting.Structure", "TSD.API.Remoting.Structure.Create",
            "TSD.API.Remoting.Geometry", "TSD.API.Remoting.Loading", "TSD.API.Remoting.Loading.Create", "TSD.API.Remoting.Materials",
            "TSD.API.Remoting.Sections", "TSD.API.Remoting.Solver", "TSD.API.Remoting.Structure.Design", "TSD.API.Remoting.Structure.Validation", "TSD.API.Remoting.Settings", "TSD.API.Remoting.Units", "TSD.API.Remoting.Foundations", "TSD.API.Remoting.Report");

    public static async Task<IApplication> AppAsync(CancellationToken ct)
    {
        if (_app != null && _app.Connected) return _app;
        _app = await ApplicationFactory.GetFirstRunningApplicationAsync(ct);
        if (_app == null) throw new Exception("Tekla Structural Designer no está abierto (o no contesta por la API).");
        return _app;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool SetHandleInformation(IntPtr h, uint mascara, uint valor);

    public static async Task<int> Main()
    {
        // TSD arranca como hijo de este proceso: sin esto hereda la entrada y la salida, y sus mensajes se mezclan con las respuestas.
        foreach (var n in new[] { -10, -11 }) SetHandleInformation(GetStdHandle(n), 1 /* HANDLE_FLAG_INHERIT */, 0);
        Console.InputEncoding = new UTF8Encoding(false);
        _salida = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(Console.Error);
        string linea;
        var entrada = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        while ((linea = await entrada.ReadLineAsync()) != null)
        {
            if (linea.Trim().Length == 0) continue;
            var resp = new JsonObject();
            try
            {
                var req = JsonNode.Parse(linea).AsObject();
                resp["id"] = req["id"]?.DeepClone();
                var cmd = (string)req["cmd"];
                var args = req["args"] as JsonObject ?? new JsonObject();
                int seg = args["timeout"] != null ? (int)args["timeout"] : 600;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seg));
                if (cmd == "salir") break;
                resp["result"] = await Ejecutar(cmd, args, cts.Token);
                resp["ok"] = true;
            }
            catch (Exception ex)
            {
                var e = ex;
                while ((e is AggregateException || e is System.Reflection.TargetInvocationException) && e.InnerException != null) e = e.InnerException;
                var lineas = e.Message.Split((char)10).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("at ") && !l.StartsWith("---") && !l.StartsWith("An exception occurred during a call from API")).Distinct().Take(4);
                resp["ok"] = false;
                resp["error"] = (e is ErrorPuente || e is CompilationErrorException ? "" : e.GetType().Name + ": ") + string.Join(" | ", lineas);
            }
            _salida.WriteLine(resp.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        return 0;
    }

    static async Task<JsonNode> Ejecutar(string cmd, JsonObject args, CancellationToken ct)
    {
        if (cmd == "ping") return new JsonObject { ["puente"] = "tsd", ["version"] = "1.0" };
        if (cmd == "estado")
        {
            var infos = (await ApplicationFactory.GetRunningApplicationInfosAsync(ct)).ToList();
            var o = new JsonObject { ["abierto"] = infos.Count > 0, ["instalados"] = new JsonArray(ApplicationFactory.GetInstalledApplicationVersions().Select(v => (JsonNode)v.ToString()).ToArray()) };
            if (infos.Count == 0) return o;
            var app = await AppAsync(ct);
            o["version"] = await app.GetVersionStringAsync(ct);
            o["titulo"] = await app.GetApplicationTitleAsync(ct);
            var doc = await app.GetDocumentAsync(ct);
            o["documento"] = doc?.Path;
            o["hay_documento"] = doc != null;
            return o;
        }
        if (cmd == "arrancar")
        {
            _app = await ApplicationFactory.StartNewApplicationAsync(ct, 180000, null, null);
            return new JsonObject { ["version"] = await _app.GetVersionStringAsync(ct) };
        }
        var g = new Globales { ct = ct, args = args };
        g.App = await AppAsync(ct);
        g.Doc = await g.App.GetDocumentAsync(ct);
        if (g.Doc != null) g.Model = await g.Doc.GetModelAsync(ct);
        if (cmd != "eval")
        {
            var mi = typeof(Comandos).GetMethod(cmd, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.IgnoreCase);
            if (mi == null) throw new ErrorPuente("Comando desconocido: " + cmd);
            return await (Task<JsonNode>)mi.Invoke(null, new object[] { new Ctx { App = g.App, Doc = g.Doc, Model = g.Model, ct = ct }, args });
        }
        var codigo = (string)args["code"];
        var r = await CSharpScript.EvaluateAsync<object>(codigo, _opts, g, typeof(Globales), ct);
        JsonNode valor;
        if (r is JsonNode jn) valor = jn;
        else if (r == null) valor = null;
        else { try { valor = JsonSerializer.SerializeToNode(r); } catch { valor = r.ToString(); } }
        if (g.log.Length == 0) return valor;
        return new JsonObject { ["valor"] = valor, ["salida"] = g.log.ToString() };
    }
}
