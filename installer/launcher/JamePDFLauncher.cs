using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("JamesPDF")]
[assembly: AssemblyDescription("James PDF 4.2.3 launcher")]
[assembly: AssemblyCompany("Cybereun")]
[assembly: AssemblyProduct("James PDF")]
[assembly: AssemblyCopyright("Copyright (C) 2026 Cybereun")]
[assembly: AssemblyFileVersion("4.2.3.0")]
[assembly: AssemblyVersion("4.2.3.0")]

internal static class Program
{
    private const int DefaultPort = 5200;
    private const string AppVersion = "4.2.3";
    private const string AppTitle = "James PDF " + AppVersion;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            int port = ParsePort(args);
            bool noBrowser = HasArg(args, "--no-browser");
            bool checkOnly = HasArg(args, "--check-only");

            string baseDir = GetExecutableDirectory();
            string appDir = Path.Combine(baseDir, "app");
            string serverScript = Path.Combine(appDir, "server.js");
            string nodeExe = Path.Combine(baseDir, "node.exe");

            if (!File.Exists(serverScript))
            {
                ShowError(
                    AppTitle + " source file was not found.\n\n" +
                    "Expected path:\n" + serverScript + "\n\n" +
                    "Please reinstall " + AppTitle + " or check the installer package structure.");
                return 2;
            }

            if (!File.Exists(nodeExe))
            {
                ShowError(
                    "Bundled Node.js runtime was not found.\n\n" +
                    "Expected path:\n" + nodeExe + "\n\n" +
                    "Please reinstall " + AppTitle + ".");
                return 3;
            }

            if (checkOnly)
            {
                return 0;
            }

            try
            {
                port = GetServerPort(nodeExe, appDir, port);
            }
            catch (Exception ex)
            {
                ShowError(AppTitle + " server did not start.\n\n" + ex.Message);
                return 4;
            }

            if (!noBrowser)
            {
                OpenAppWindow("http://localhost:" + port + "/");
            }

            return 0;
        }
        catch (Exception ex)
        {
            ShowError(AppTitle + " failed to launch.\n\n" + ex.Message);
            return 1;
        }
    }

    private static string GetExecutableDirectory()
    {
        string location = Assembly.GetExecutingAssembly().Location;
        string dir = Path.GetDirectoryName(location);
        if (!String.IsNullOrEmpty(dir))
        {
            return dir;
        }

        return AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static int GetServerPort(string nodeExe, string appDir, int preferredPort)
    {
        string scope;
        using (SHA256 hash = SHA256.Create())
        {
            string key = appDir.ToUpperInvariant() + "|" + AppVersion + "|" + preferredPort;
            scope = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "");
        }

        string startupDirectory = Path.Combine(Path.GetTempPath(), "JamesPDF");
        Directory.CreateDirectory(startupDirectory);
        string startupFile = Path.Combine(startupDirectory, scope + ".status");
        using (Mutex startupLock = new Mutex(false, @"Local\JamesPDF-" + scope))
        {
            try
            {
                if (!startupLock.WaitOne(20000))
                {
                    throw new TimeoutException("Another James PDF launch did not finish in time.");
                }
            }
            catch (AbandonedMutexException)
            {
                // The previous launcher exited. Check its status before starting another server.
            }

            try
            {
                int port;
                int processId;
                if (TryReadServerStatus(startupFile, out port, out processId) && IsJamesPdfReady(port, processId))
                {
                    return port;
                }
                if (IsJamesPdfReady(preferredPort, null))
                {
                    return preferredPort;
                }

                File.Delete(startupFile);
                using (Process server = StartServer(nodeExe, appDir, preferredPort, startupFile))
                {
                    return WaitForServer(server, startupFile);
                }
            }
            finally
            {
                startupLock.ReleaseMutex();
            }
        }
    }

    private static Process StartServer(string nodeExe, string appDir, int port, string startupFile)
    {
        ProcessStartInfo info = new ProcessStartInfo();
        info.FileName = nodeExe;
        info.Arguments = "\"server.js\"";
        info.WorkingDirectory = appDir;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.WindowStyle = ProcessWindowStyle.Hidden;
        info.EnvironmentVariables["PORT"] = port.ToString();
        info.EnvironmentVariables["JAMEPDF_STARTUP_FILE"] = startupFile;

        return Process.Start(info);
    }

    private static int WaitForServer(Process server, string startupFile)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 15000)
        {
            if (server.HasExited)
            {
                string status = ReadStartupStatus(startupFile);
                const string errorPrefix = "ERROR\n";
                string message = status.StartsWith(errorPrefix, StringComparison.Ordinal)
                    ? status.Substring(errorPrefix.Length)
                    : "Node.js exited during startup (exit code " + server.ExitCode + ").";
                throw new InvalidOperationException(message);
            }

            int port;
            int processId;
            if (TryReadServerStatus(startupFile, out port, out processId) && processId == server.Id)
            {
                return port;
            }
            Thread.Sleep(100);
        }

        if (!server.HasExited)
        {
            server.Kill();
            server.WaitForExit(1000);
        }
        throw new TimeoutException("Node.js did not report a listening port within 15 seconds.");
    }

    private static string ReadStartupStatus(string startupFile)
    {
        try
        {
            using (FileStream stream = File.Open(startupFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader reader = new StreamReader(stream))
            {
                return reader.ReadToEnd();
            }
        }
        catch (IOException)
        {
            return String.Empty;
        }
    }

    private static bool TryReadServerStatus(string startupFile, out int port, out int processId)
    {
        string[] fields = ReadStartupStatus(startupFile).Split(' ');
        port = 0;
        processId = 0;
        return fields.Length == 2 &&
               Int32.TryParse(fields[0], out port) && port > 0 && port < 65536 &&
               Int32.TryParse(fields[1], out processId) && processId > 0;
    }

    private static bool IsJamesPdfReady(int port, int? expectedProcessId)
    {
        try
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/api/launcher/ready");
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.Timeout = 750;

            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            {
                string marker = response.Headers["X-JamePDF-Server"] ?? String.Empty;
                string prefix = AppVersion + " ";
                int processId;
                return response.StatusCode == HttpStatusCode.NoContent &&
                       marker.StartsWith(prefix, StringComparison.Ordinal) &&
                       Int32.TryParse(marker.Substring(prefix.Length), out processId) && processId > 0 &&
                       (!expectedProcessId.HasValue || processId == expectedProcessId.Value);
            }
        }
        catch (WebException)
        {
            return false;
        }
    }

    private static void OpenAppWindow(string url)
    {
        string browserExe = FindChromiumBrowser();
        if (String.IsNullOrEmpty(browserExe))
        {
            OpenBrowser(url);
            return;
        }

        string profileDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "JamesPDF",
            "AppWindowProfile");
        Directory.CreateDirectory(profileDir);

        ProcessStartInfo info = new ProcessStartInfo();
        info.FileName = browserExe;
        info.Arguments =
            "--app=" + QuoteArgument(url) +
            " --user-data-dir=" + QuoteArgument(profileDir) +
            " --no-first-run" +
            " --no-default-browser-check" +
            " --disable-default-apps" +
            " --disable-features=Translate";
        info.UseShellExecute = false;
        info.CreateNoWindow = false;
        Process.Start(info);
    }

    private static string FindChromiumBrowser()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string[] candidates = new string[]
        {
            Path.Combine(programFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(programFiles, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(localAppData, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(programFiles, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(programFilesX86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(localAppData, "Google", "Chrome", "Application", "chrome.exe"),
        };

        foreach (string candidate in candidates)
        {
            if (!String.IsNullOrEmpty(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        string fromPath = FindOnPath("msedge.exe");
        if (!String.IsNullOrEmpty(fromPath))
        {
            return fromPath;
        }

        return FindOnPath("chrome.exe");
    }

    private static string FindOnPath(string fileName)
    {
        string pathValue = Environment.GetEnvironmentVariable("PATH") ?? String.Empty;
        string[] dirs = pathValue.Split(Path.PathSeparator);
        foreach (string dir in dirs)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(dir))
                {
                    continue;
                }

                string candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return String.Empty;
    }

    private static string QuoteArgument(string value)
    {
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    private static void OpenBrowser(string url)
    {
        ProcessStartInfo info = new ProcessStartInfo();
        info.FileName = url;
        info.UseShellExecute = true;
        Process.Start(info);
    }

    private static bool HasArg(string[] args, string name)
    {
        foreach (string arg in args)
        {
            if (String.Equals(arg, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int ParsePort(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg.StartsWith("--port=", StringComparison.OrdinalIgnoreCase))
            {
                int port;
                if (Int32.TryParse(arg.Substring("--port=".Length), out port) && port > 0 && port < 65536)
                {
                    return port;
                }
            }
        }

        return DefaultPort;
    }

    private static void ShowError(string message)
    {
        MessageBox.Show(message, AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}

