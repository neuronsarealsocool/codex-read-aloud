using System;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Web.Script.Serialization;
class Host {
    public class Request { public string action { get; set; } public string text { get; set; } }
    static void Main() {
        var json = new JavaScriptSerializer();
        string result;
        try {
            var input = new BinaryReader(Console.OpenStandardInput());
            int size = input.ReadInt32();
            if (size < 1 || size > 180000) return;
            var req = json.Deserialize<Request>(Encoding.UTF8.GetString(input.ReadBytes(size)));
            bool stop = req.action == "stop";
            if (!stop && (req.action != "read" || String.IsNullOrWhiteSpace(req.text) || req.text.Length > 24000)) return;
            string script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"scripts","reader.ps1");
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \""+script+"\" -Mode "+(stop?"Stop":"Companion")) {
                UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, RedirectStandardOutput=true };
            using (var p = Process.Start(info)) {
                if (!stop) {
                    var data = Encoding.UTF8.GetBytes(json.Serialize(new {text=req.text,id="edge-"+Guid.NewGuid().ToString("N")}));
                    p.StandardInput.BaseStream.Write(data,0,data.Length);
                }
                p.StandardInput.Close();
                if (!p.WaitForExit(12000)) { p.Kill(); throw new Exception(); }
                if (p.ExitCode != 0) throw new Exception();
                result = stop ? "{}" : p.StandardOutput.ReadToEnd().Trim();
                json.DeserializeObject(result);
            }
        } catch { result = "{\"error\":\"Windows reader unavailable\"}"; }
        var output = new BinaryWriter(Console.OpenStandardOutput());
        byte[] bytes = Encoding.UTF8.GetBytes(result);
        output.Write(bytes.Length); output.Write(bytes); output.Flush();
    }
}
