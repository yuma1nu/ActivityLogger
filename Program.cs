using System.Security.Principal;

namespace ActivityLogger;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using WindowsIdentity user = WindowsIdentity.GetCurrent();
        using var instance = new Mutex(true, $@"Global\ActivityLogger.{user.User?.Value}", out bool firstInstance);
        if (!firstInstance)
        {
            return;
        }

        ApplicationConfiguration.Initialize();
        try
        {
            string dataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ActivityLogger");
            using var context = new TrayApplication(dataDirectory);
            Application.Run(context);
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "ActivityLogger", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
