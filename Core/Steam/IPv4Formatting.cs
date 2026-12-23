namespace TinySteamClient.Steam;

/// <summary>IPv4 formatting helpers (host byte order, as the Steamworks API passes addresses).</summary>
internal static class IPv4Formatting
{
    extension(uint address)
    {
        /// <summary>Formats an IPv4 address in host byte order as dotted decimal.</summary>
        public string ToIPv4String()
        {
            return address == 0
                ? "0.0.0.0"
                : $"{address >> 24}.{(address >> 16) & 0xFF}.{(address >> 8) & 0xFF}.{address & 0xFF}";
        }
    }
}
