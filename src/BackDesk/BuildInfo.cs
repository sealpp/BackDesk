using System.Reflection;

namespace BackDesk;

internal static class BuildInfo
{
    internal static string Version => Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
}
