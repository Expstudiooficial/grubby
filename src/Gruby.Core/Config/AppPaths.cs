namespace Gruby.Core.Config;

/// <summary>Where Gruby keeps its data. Overridable for tests and portable mode.</summary>
public sealed class AppPaths
{
    public string RoamingDir { get; }
    public string LocalDir { get; }
    public string SettingsFile => Path.Combine(RoamingDir, "settings.json");
    public string DatabaseFile => Path.Combine(LocalDir, "gruby.db");
    public string LogFile => Path.Combine(LocalDir, "logs", "gruby.log");
    public string BackupDir => Path.Combine(LocalDir, "backups");
    public string DefaultWorkspace { get; }

    public AppPaths(string? rootOverride = null)
    {
        if (rootOverride is not null)
        {
            RoamingDir = Path.Combine(rootOverride, "roaming");
            LocalDir = Path.Combine(rootOverride, "local");
            DefaultWorkspace = Path.Combine(rootOverride, "workspace");
        }
        else
        {
            RoamingDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Gruby");
            LocalDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gruby");
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrEmpty(docs)) docs = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            DefaultWorkspace = Path.Combine(docs, "Gruby Workspace");
        }
    }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(RoamingDir);
        Directory.CreateDirectory(LocalDir);
        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
        Directory.CreateDirectory(BackupDir);
        Directory.CreateDirectory(DefaultWorkspace);
    }
}
