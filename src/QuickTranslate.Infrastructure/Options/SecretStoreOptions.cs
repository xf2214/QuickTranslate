namespace QuickTranslate.Infrastructure.Options;

public class SecretStoreOptions
{
    internal const string LegacyRelativeDirectory = ".data/secrets";
    public string DataDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuickTranslate", "secrets");
    public string EntropyFile { get; set; } = "entropy.dat";
}
