using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace ActivityLogger;

internal sealed record PendingUpload(string FileName, string Account, string Folder);

internal sealed class GraphModuleMissingException : Exception;

internal sealed class GraphUpload
{
    private const int ModuleMissing = 10;
    private const string Command = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $module = 'Microsoft.Graph.Authentication'
        try {
            if ($env:ACTIVITYLOGGER_GRAPH_ACTION -eq 'install') {
                if (Get-Command Install-PSResource -ErrorAction SilentlyContinue) {
                    Install-PSResource -Name $module -Repository PSGallery -Scope CurrentUser -TrustRepository | Out-Null
                } else {
                    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
                    $repository = [uri](Get-PSRepository -Name PSGallery).SourceLocation
                    if ($repository.Scheme -ne 'https' -or $repository.Host -ne 'www.powershellgallery.com') {
                        throw 'PSGallery の登録先を確認してください。'
                    }
                    if (-not (Get-PackageProvider -Name NuGet -ListAvailable -ErrorAction SilentlyContinue)) {
                        Install-PackageProvider -Name NuGet -MinimumVersion 2.8.5.201 -Scope CurrentUser -Force | Out-Null
                    }
                    Install-Module -Name $module -Repository PSGallery -Scope CurrentUser -Force | Out-Null
                }
                Import-Module $module
                exit 0
            }

            if (-not (Get-Module -ListAvailable -Name $module)) { exit 10 }
            Import-Module $module
            $account = $env:ACTIVITYLOGGER_GRAPH_ACCOUNT
            $options = @{ Scopes = 'Files.ReadWrite'; ContextScope = 'CurrentUser'; NoWelcome = $true }
            if ((Get-Command Connect-MgGraph).Parameters.ContainsKey('LoginHint')) {
                $options.LoginHint = $account
            }
            Connect-MgGraph @options | Out-Null
            if ((Get-MgContext).Account -ine $account) {
                throw 'サインインしたアカウントが設定と異なります。設定した職場のアカウントでサインインしてください。'
            }

            $item = Invoke-MgGraphRequest -Method PUT -Uri $env:ACTIVITYLOGGER_GRAPH_URI `
                -InputFilePath $env:ACTIVITYLOGGER_GRAPH_FILE -ContentType 'text/plain'
            if (-not $item.id) { throw 'Graphからアップロード完了の応答を確認できませんでした。' }
        } catch {
            [Console]::Error.WriteLine($_.Exception.Message)
            exit 1
        }
        exit 0
        """;

    private static readonly string EncodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(Command));
    private readonly string[] _hosts;

    internal GraphUpload() : this(FindPowerShell()) { }

    internal GraphUpload(string[] hosts) => _hosts = hosts;

    internal static void ValidateDestination(string account, string folder)
    {
        if (string.IsNullOrWhiteSpace(account) || !account.Contains('@') || account.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException("設定にOneDriveのサインインアカウントを入力してください。");
        }

        if (string.IsNullOrWhiteSpace(folder) || folder.Split('/').Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." ||
            part.IndexOfAny(['"', '*', ':', '<', '>', '?', '\\', '|']) >= 0 || part.Any(char.IsControl)))
        {
            throw new InvalidOperationException("設定にOneDrive内のフォルダーを入力してください（例：日報/受付）。");
        }
    }

    internal async Task UploadAsync(PendingUpload upload, string path, CancellationToken cancellationToken)
    {
        ValidateDestination(upload.Account, upload.Folder);
        if (upload.FileName != Path.GetFileName(upload.FileName) ||
            !upload.FileName.StartsWith("activity-", StringComparison.Ordinal) ||
            !upload.FileName.EndsWith(".csv", StringComparison.Ordinal) || !File.Exists(path))
        {
            throw new InvalidOperationException("送信待ちのCSVが見つかりません。送信待ちを取り消して、もう一度書き出してください。");
        }

        string target = string.Join('/', upload.Folder.Split('/').Append(upload.FileName).Select(Uri.EscapeDataString));
        foreach (string host in _hosts)
        {
            int code = await RunAsync(host, "upload", upload.Account,
                $"https://graph.microsoft.com/v1.0/me/drive/root:/{target}:/content", path, cancellationToken).ConfigureAwait(false);
            if (code == 0)
            {
                return;
            }
        }

        throw new GraphModuleMissingException();
    }

    internal Task InstallModuleAsync(CancellationToken cancellationToken) =>
        RunAsync(_hosts[0], "install", "", "", "", cancellationToken);

    private static async Task<int> RunAsync(string host, string action, string account, string uri,
        string path, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            // Graph's Windows sign-in broker uses the PowerShell console as its parent window.
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", EncodedCommand })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["ACTIVITYLOGGER_GRAPH_ACTION"] = action;
        start.Environment["ACTIVITYLOGGER_GRAPH_ACCOUNT"] = account;
        start.Environment["ACTIVITYLOGGER_GRAPH_URI"] = uri;
        start.Environment["ACTIVITYLOGGER_GRAPH_FILE"] = path;

        timeout.Token.ThrowIfCancellationRequested();
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("PowerShellを起動できませんでした。");
        using var cancellation = timeout.Token.Register(() =>
        {
            try { process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        });
        process.StandardInput.Close();
        Task<string> diagnostics = process.StandardError.ReadToEndAsync(timeout.Token);
        Task output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), output, diagnostics).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("PowerShellの処理がタイムアウトしました。サインインやネットワークの状態を確認してください。");
        }

        if (process.ExitCode is not (0 or ModuleMissing))
        {
            string message = (await diagnostics.ConfigureAwait(false)).Trim();
            throw new InvalidOperationException(message.Length == 0 ? $"PowerShellが終了しました（コード {process.ExitCode}）。" : message[..Math.Min(1000, message.Length)]);
        }

        return process.ExitCode;
    }

    private static string[] FindPowerShell()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string installed = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
        string windowsPowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var candidates = new List<string>();
        if (File.Exists(installed))
        {
            candidates.Add(installed);
        }

        string? path = Environment.GetEnvironmentVariable("PATH");
        foreach (string directory in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string entry = directory.Trim('"', ' ');
            if (Path.IsPathFullyQualified(entry) && File.Exists(Path.Combine(entry, "pwsh.exe")))
            {
                candidates.Add(Path.Combine(entry, "pwsh.exe"));
                break;
            }
        }

        candidates.Add(windowsPowerShell);
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
