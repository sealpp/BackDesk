using System.Diagnostics;
using System.Text.Json;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length != 1) return;
        string output = Path.GetFullPath(args[0]);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        using var form = new Form { Text = "BackDesk automation check", ClientSize = new Size(600, 360), Font = new Font("Segoe UI", 11), Padding = new Padding(20), StartPosition = FormStartPosition.CenterScreen };
        var header = new Label { Text = $"Windows Session {Process.GetCurrentProcess().SessionId}", AutoSize = false, Height = 44, Dock = DockStyle.Top };
        var input = new TextBox { AccessibleName = "Test input", Multiline = true, Dock = DockStyle.Fill };
        var button = new Button { Text = "Verify", AccessibleName = "Verify", Height = 48, Dock = DockStyle.Bottom };
        int clicks = 0;
        void Save() => File.WriteAllText(output, JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId = Process.GetCurrentProcess().SessionId, value = input.Text, clicks }));
        input.TextChanged += (_, _) => Save();
        button.Click += (_, _) => { clicks++; button.Text = "Verified"; Save(); };
        form.Controls.Add(input); form.Controls.Add(header); form.Controls.Add(button);
        form.Shown += (_, _) => Save();
        Application.Run(form);
    }
}
