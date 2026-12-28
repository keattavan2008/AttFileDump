using System;

namespace AttFileDump
{
    /// <summary>Element type as written in the XML: "BRAN", or "BRAN MEM" for the members of a BRAN.</summary>
    internal static class ElementTypeName
    {
        public static string Parse(string text, out bool members)
        {
            string[] words = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            members = words.Length == 2 &&
                      (words[1].Equals("MEM", StringComparison.OrdinalIgnoreCase) ||
                       words[1].Equals("MEMB", StringComparison.OrdinalIgnoreCase) ||
                       words[1].Equals("MEMBERS", StringComparison.OrdinalIgnoreCase));
            return members ? words[0] : text.Trim();
        }
    }
}
