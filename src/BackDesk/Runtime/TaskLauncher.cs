using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace BackDesk.Runtime;

internal static class TaskLauncher
{
    internal static string Quote(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"')) return argument;
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
            result.Append(c);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    internal static string Run(string executable, IEnumerable<string> arguments, int session, string role)
    {
        string name = $"BackDesk-{role}-{Guid.NewGuid():N}";
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        service.Connect();
        dynamic root = service.GetFolder(@"\");
        dynamic definition = service.NewTask(0);
        string user = WindowsIdentity.GetCurrent().User!.Value;
        definition.Principal.UserId = user;
        definition.Principal.LogonType = 3;
        definition.Principal.RunLevel = 0;
        definition.Settings.Enabled = true;
        definition.Settings.Hidden = true;
        definition.Settings.AllowDemandStart = true;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = "PT0S";
        dynamic action = definition.Actions.Create(0);
        action.Path = executable;
        action.Arguments = string.Join(' ', arguments.Select(Quote));
        action.WorkingDirectory = Path.GetDirectoryName(executable)!;
        try
        {
            dynamic task = root.RegisterTaskDefinition(name, definition, 6, user, null, 3, null);
            task.RunEx(null, 4, session, "");
            return name;
        }
        catch
        {
            try { root.DeleteTask(name, 0); } catch { }
            throw;
        }
    }

    internal static void Remove(string? name)
    {
        if (name is null) return;
        try
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            service.Connect();
            service.GetFolder(@"\").DeleteTask(name, 0);
        }
        catch (Exception error) { Log.Error("temporary task cleanup", error); }
    }

    internal static ProcessStartInfo ProcessInfo(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }
}
