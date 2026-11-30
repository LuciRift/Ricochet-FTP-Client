using System.Globalization;
using Ricochet.Ftp.Core.Diagnostics;
using Ricochet.Ftp.Core.Sites;
using Ricochet.Ftp.Core.Transfers;

namespace Ricochet.Ftp.ViewModels;

/// <summary>
/// The new/edit site sheet, which takes over the detail column.
/// </summary>
/// <remarks>
/// The password box starts empty when editing. Left empty, the saved
/// password stays as it is; anything typed replaces it. The saved value is
/// never read back into the form.
/// </remarks>
public sealed class SiteEditorViewModel : Observable
{
    private readonly ShellViewModel _shell;
    private readonly SitesViewModel _sites;
    private Site _draft = new();
    private bool _isOpen;
    private bool _isNew;
    private string _password = string.Empty;
    private string _port = string.Empty;
    private string _problem = string.Empty;
    private string _testResult = string.Empty;
    private bool _testOk;
    private bool _hasSavedSecret;

    public SiteEditorViewModel(ShellViewModel shell, SitesViewModel sites)
    {
        _shell = shell;
        _sites = sites;
        Save = new Command(SaveDraft);
        Cancel = new Command(Close);
        Test = new AsyncCommand(TestAsync);
    }

    public Command Save { get; }

    public Command Cancel { get; }

    public AsyncCommand Test { get; }

    public bool IsOpen
    {
        get => _isOpen;
        private set
        {
            if (Set(ref _isOpen, value)) _sites.RaiseLayout();
        }
    }

    public Guid? EditingId => _isNew ? null : _draft.Id;

    public string Heading => _isNew ? "New site" : "Edit site";

    public string SaveLabel => _isNew ? "Save site" : "Save changes";

    public static IReadOnlyList<string> Protocols { get; } = (string[])["FTP / FTPS", "SFTP (SSH)", "WebDAV", "S3-compatible"];

    public static IReadOnlyList<string> Encryptions { get; } =
        (string[])["None (plain FTP, insecure)", "Explicit TLS (FTPES)", "Implicit TLS (FTPS, port 990)"];

    public static IReadOnlyList<string> AuthKinds { get; } = (string[])["Password", "Private key file", "Anonymous"];

    public string Name
    {
        get => _draft.Name;
        set { _draft.Name = value; Raise(); }
    }

    public int ProtocolIndex
    {
        get => (int)_draft.Protocol;
        set
        {
            if (value < 0 || (int)_draft.Protocol == value) return;
            _draft.Protocol = (Protocol)value;
            if (_draft.Protocol != Protocol.Sftp && _draft.Auth == AuthKind.PrivateKey) _draft.Auth = AuthKind.Password;
            RaiseShape();
        }
    }

    public string Host
    {
        get => _draft.Host;
        set { _draft.Host = value.Trim(); Raise(); }
    }

    public string Port
    {
        get => _port;
        set => Set(ref _port, value);
    }

    public string PortPlaceholder => Site.DefaultPort(_draft.Protocol, _draft.Encryption, _draft.Secure).ToString(CultureInfo.InvariantCulture);

    public string User
    {
        get => _draft.User;
        set { _draft.User = value.Trim(); Raise(); }
    }

    public string Password
    {
        get => _password;
        set => Set(ref _password, value);
    }

    public string PasswordPlaceholder => _hasSavedSecret ? "Saved. Leave blank to keep it." : string.Empty;

    public int AuthIndex
    {
        get => (int)_draft.Auth;
        set
        {
            if (value < 0 || (int)_draft.Auth == value) return;
            _draft.Auth = (AuthKind)value;
            RaiseShape();
        }
    }

    public string KeyPath
    {
        get => _draft.KeyPath ?? string.Empty;
        set { _draft.KeyPath = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Raise(); }
    }

    public int EncryptionIndex
    {
        get => (int)_draft.Encryption;
        set
        {
            if (value < 0 || (int)_draft.Encryption == value) return;
            _draft.Encryption = (FtpEncryption)value;
            RaiseShape();
        }
    }

    public bool Passive
    {
        get => _draft.Passive;
        set { _draft.Passive = value; Raise(); }
    }

    public bool Secure
    {
        get => _draft.Secure;
        set { _draft.Secure = value; RaiseShape(); }
    }

    public string RemotePath
    {
        get => _draft.RemotePath ?? string.Empty;
        set { _draft.RemotePath = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Raise(); }
    }

    public string LocalPath
    {
        get => _draft.LocalPath ?? string.Empty;
        set { _draft.LocalPath = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Raise(); }
    }

    public string BasePath
    {
        get => _draft.BasePath ?? string.Empty;
        set { _draft.BasePath = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Raise(); }
    }

    public string Region
    {
        get => _draft.Region ?? string.Empty;
        set { _draft.Region = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Raise(); }
    }

    public string Bucket
    {
        get => _draft.Bucket ?? string.Empty;
        set { _draft.Bucket = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Raise(); }
    }

    public bool PathStyle
    {
        get => _draft.PathStyle;
        set { _draft.PathStyle = value; Raise(); }
    }

    public string Group
    {
        get => _draft.Group ?? string.Empty;
        set { _draft.Group = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); Raise(); }
    }

    public string Notes
    {
        get => _draft.Notes ?? string.Empty;
        set { _draft.Notes = string.IsNullOrWhiteSpace(value) ? null : value; Raise(); }
    }

    public bool IsFtp => _draft.Protocol == Protocol.Ftp;

    public bool IsSftp => _draft.Protocol == Protocol.Sftp;

    public bool IsWebDav => _draft.Protocol == Protocol.WebDav;

    public bool IsS3 => _draft.Protocol == Protocol.S3;

    public bool IsHttp => IsWebDav || IsS3;

    public bool ShowAuthChoice => !IsS3;

    /// <summary>FTP and WebDAV get a simple anonymous switch; SFTP has its
    /// own picker with key files, and S3 always needs keys.</summary>
    public bool ShowAnonymousChoice => IsFtp || IsWebDav;

    public bool Anonymous
    {
        get => _draft.Auth == AuthKind.Anonymous;
        set
        {
            _draft.Auth = value ? AuthKind.Anonymous : AuthKind.Password;
            RaiseShape();
        }
    }

    public bool ShowUser => _draft.Auth != AuthKind.Anonymous;

    public bool ShowPassword => _draft.Auth != AuthKind.Anonymous;

    public bool ShowKey => IsSftp && _draft.Auth == AuthKind.PrivateKey;

    public bool PlainFtpWarning => IsFtp && _draft.Encryption == FtpEncryption.None && _draft.Auth != AuthKind.Anonymous;

    public string HostLabel => IsS3 ? "ENDPOINT" : "HOST";

    public string HostPlaceholder => IsS3 ? "Empty for AWS, or e.g. <account>.r2.cloudflarestorage.com" : "ftp.example.com";

    public string UserLabel => IsS3 ? "ACCESS KEY ID" : "USER NAME";

    public string PasswordLabel => IsS3 ? "SECRET ACCESS KEY" : ShowKey ? "KEY PASSPHRASE" : "PASSWORD";

    public string Problem
    {
        get => _problem;
        private set
        {
            if (Set(ref _problem, value)) Raise(nameof(HasProblem));
        }
    }

    public bool HasProblem => Problem.Length > 0;

    public string TestResult
    {
        get => _testResult;
        private set
        {
            if (Set(ref _testResult, value)) Raise(nameof(HasTestResult));
        }
    }

    public bool HasTestResult => TestResult.Length > 0;

    public bool TestOk
    {
        get => _testOk;
        private set => Set(ref _testOk, value);
    }

    public void OpenNew()
    {
        _isNew = true;
        _hasSavedSecret = false;
        Load(new Site { Encryption = FtpEncryption.Explicit, LocalPath = _shell.Preferences.LastLocalFolder });
    }

    public void OpenEdit(Site site)
    {
        _isNew = false;
        _hasSavedSecret = _shell.Store.ReadSecret(site) is { Length: > 0 };
        Load(site.Clone());
    }

    public void Close() => IsOpen = false;

    private void Load(Site site)
    {
        _draft = site;
        _password = string.Empty;
        _port = site.Port > 0 ? site.Port.ToString(CultureInfo.InvariantCulture) : string.Empty;
        Problem = string.Empty;
        TestResult = string.Empty;
        Raise(string.Empty);
        IsOpen = true;
    }

    private void RaiseShape()
    {
        Raise(string.Empty);
    }

    /// <summary>Checks the form, returning the site to save or null with
    /// <see cref="Problem"/> set.</summary>
    private Site? Validate()
    {
        var site = _draft.Clone();
        if (string.IsNullOrWhiteSpace(site.Name))
        {
            site.Name = string.IsNullOrWhiteSpace(site.Host)
                ? (site.Protocol == Protocol.S3 ? site.Bucket ?? "S3" : string.Empty)
                : site.Host;
        }

        if (site.Protocol != Protocol.S3 && string.IsNullOrWhiteSpace(site.Host))
        {
            Problem = "Enter the server's host name or IP address.";
            return null;
        }
        if (site.Host.Contains("://", StringComparison.Ordinal))
        {
            Problem = "Enter just the host name, without ftp:// or https://. Pick the protocol above instead.";
            return null;
        }

        if (string.IsNullOrWhiteSpace(_port))
        {
            site.Port = 0;
        }
        else if (int.TryParse(_port, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536)
        {
            site.Port = port == Site.DefaultPort(site.Protocol, site.Encryption, site.Secure) ? 0 : port;
        }
        else
        {
            Problem = "The port must be a number from 1 to 65535, or empty for the usual one.";
            return null;
        }

        if (site.Auth != AuthKind.Anonymous && string.IsNullOrWhiteSpace(site.User))
        {
            Problem = site.Protocol == Protocol.S3 ? "Enter the access key ID." : "Enter the user name, or choose Anonymous.";
            return null;
        }

        if (site.Protocol == Protocol.Sftp && site.Auth == AuthKind.PrivateKey && !File.Exists(site.KeyPath))
        {
            Problem = "Choose a private key file that exists on this PC.";
            return null;
        }

        if (site.Protocol == Protocol.S3) site.Auth = site.Auth == AuthKind.Anonymous ? AuthKind.Anonymous : AuthKind.Password;

        Problem = string.Empty;
        return site;
    }

    private void SaveDraft()
    {
        var site = Validate();
        if (site is null) return;

        try
        {
            // Empty means "keep what is saved" when editing, "none" when new.
            string? secret = _password.Length > 0 ? _password : _isNew ? string.Empty : null;
            _shell.Store.Save(site, secret);
        }
        catch (Exception ex)
        {
            Problem = "Couldn't save: " + ex.Message;
            return;
        }

        Log.Info($"{(_isNew ? "Added" : "Updated")} site {site.Name} ({site.ProtocolLabel})");
        _password = string.Empty;
        IsOpen = false;
        _sites.Saved(site);
    }

    private async Task TestAsync()
    {
        var site = Validate();
        if (site is null) return;

        TestResult = string.Empty;
        Testing = true;
        var secret = _password.Length > 0 ? _password : null;
        var fs = _shell.Factory.Create(site, secret);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await fs.ConnectAsync(timeout.Token);
            var home = fs.HomePath;
            var listing = await fs.ListAsync(string.IsNullOrWhiteSpace(site.RemotePath) ? home : site.RemotePath, timeout.Token);
            TestOk = true;
            TestResult = $"Connected. {listing.Count} item{(listing.Count == 1 ? string.Empty : "s")} in {(string.IsNullOrWhiteSpace(site.RemotePath) ? home : site.RemotePath)}.";
        }
        catch (Exception ex)
        {
            TestOk = false;
            TestResult = "Couldn't connect: " + TransferQueue.Describe(ex);
        }
        finally
        {
            await fs.DisposeAsync();
            Testing = false;
        }
    }

    public bool Testing
    {
        get => _testing;
        private set => Set(ref _testing, value);
    }

    private bool _testing;
}
