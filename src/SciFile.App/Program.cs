namespace SciFile.App;

internal static partial class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // No command line operations are supported. Leave the current user's library untouched.
        if (args.Length != 0)
        {
            Environment.ExitCode = 2;
            return;
        }
        // Advertise the running application before checking Setup. The installer takes
        // the other half of this handshake before it writes or removes program files.
        using (var running = new Mutex(false, @"Local\SciFile.Running"))
        {
            if (Mutex.TryOpenExisting(@"Local\SciFile.Maintenance", out var maintenance))
            {
                maintenance.Dispose();
                System.Windows.MessageBox.Show("正在安装或卸载 SciFile，请完成后再打开。", "SciFile");
                return;
            }
            App.Main();
        }
    }
}
