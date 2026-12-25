namespace HelperProtocol;

/// <summary>Where the packages put things. The packaging scripts and the service file repeat these.</summary>
public static class HelperPaths
{
    public const string Socket = "/run/lanehop-helper/helper.sock";

    /// <summary>The only program the helper answers.</summary>
    public const string App = "/usr/lib/lanehop/Lanehop";
}
