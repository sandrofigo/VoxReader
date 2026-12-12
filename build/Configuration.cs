sealed class Configuration(string value) : Enumeration<Configuration, string>(value)
{
    public static readonly Configuration Debug = new(nameof(Debug));
    public static readonly Configuration Release = new(nameof(Release));
}
