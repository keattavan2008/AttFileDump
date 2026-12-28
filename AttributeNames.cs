using System.Text.RegularExpressions;

namespace AttFileDump
{
    /// <summary>Attribute names in the XML that are not AVEVA attribute names.</summary>
    internal static class AttributeNames
    {
        private static readonly Regex PointBore = new Regex(@"^P\s*([0-9]{1,4})\s*BORE?$", RegexOptions.IgnoreCase);

        /// <summary>
        /// "P1BORE" or "P1 BORE" = the bore of p-point 1. AVEVA has no attribute of that name: it is
        /// PPBORE with the p-point number as qualifier.
        /// </summary>
        public static bool TryParsePointBore(string name, out int point)
        {
            Match match = PointBore.Match(name.Trim());
            point = match.Success ? int.Parse(match.Groups[1].Value) : 0;
            return match.Success;
        }
    }
}
