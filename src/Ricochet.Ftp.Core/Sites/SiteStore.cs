using Ricochet.Ftp.Core.Security;
using Ricochet.Ftp.Core.Storage;

namespace Ricochet.Ftp.Core.Sites;

/// <summary>
/// The saved sites: <c>sites.json</c> for the details, Credential Manager
/// for the secrets.
/// </summary>
public sealed class SiteStore
{
    private readonly string _path;
    private readonly ICredentialStore _secrets;
    private readonly object _gate = new();
    private List<Site> _sites;

    public SiteStore(string path, ICredentialStore secrets)
    {
        _path = path;
        _secrets = secrets;
        _sites = JsonFile.Read(path, () => new SiteFile()).Sites;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<Site> All
    {
        get
        {
            lock (_gate) return _sites.Select(site => site.Clone()).ToList();
        }
    }

    public Site? Find(Guid id)
    {
        lock (_gate) return _sites.FirstOrDefault(site => site.Id == id)?.Clone();
    }

    /// <summary>Adds or replaces a site. A null <paramref name="secret"/>
    /// leaves the saved one alone; an empty one removes it.</summary>
    public void Save(Site site, string? secret = null)
    {
        lock (_gate)
        {
            var index = _sites.FindIndex(existing => existing.Id == site.Id);
            if (index >= 0) _sites[index] = site.Clone();
            else _sites.Add(site.Clone());
            Persist();
        }

        if (secret is not null)
        {
            if (secret.Length == 0) _secrets.Delete(site.SecretTarget);
            else _secrets.Write(site.SecretTarget, site.User, secret);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SaveMany(IEnumerable<(Site Site, string? Secret)> entries)
    {
        var list = entries.ToList();
        lock (_gate)
        {
            foreach (var (site, _) in list)
            {
                var index = _sites.FindIndex(existing => existing.Id == site.Id);
                if (index >= 0) _sites[index] = site.Clone();
                else _sites.Add(site.Clone());
            }
            Persist();
        }
        foreach (var (site, secret) in list)
        {
            if (!string.IsNullOrEmpty(secret)) _secrets.Write(site.SecretTarget, site.User, secret);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Delete(Guid id)
    {
        lock (_gate)
        {
            _sites.RemoveAll(site => site.Id == id);
            Persist();
        }
        _secrets.Delete(Site.SecretTargetFor(id));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Touch(Guid id)
    {
        lock (_gate)
        {
            var site = _sites.FirstOrDefault(s => s.Id == id);
            if (site is null) return;
            site.LastConnected = DateTimeOffset.Now;
            Persist();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public string? ReadSecret(Site site) => _secrets.Read(site.SecretTarget)?.Secret;

    private void Persist() => JsonFile.Write(_path, new SiteFile { Sites = _sites });

    private sealed class SiteFile
    {
        public int Version { get; set; } = 1;

        public List<Site> Sites { get; set; } = [];
    }
}
