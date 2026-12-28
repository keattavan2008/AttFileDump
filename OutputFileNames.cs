using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AttFileDump
{
    /// <summary>File names (without folder and extension) for the exported root elements.</summary>
    internal static class OutputFileNames
    {
        private static readonly Regex UnsafeCharacters = new Regex(@"[/\\?%*:|""<>]+", RegexOptions.Compiled);

        /// <summary>
        /// One unique name per root, in the same order. Different element names can give the same file
        /// name (/A/B, /A:B and /A_B). Every root in such a group gets its reference number added, so
        /// a name does not depend on the export order and no file overwrites another.
        /// </summary>
        /// <param name="elementNames">Full element names.</param>
        /// <param name="references">Element references (=123/456), same order as the names.</param>
        /// <param name="prefix">Optional file prefix.</param>
        /// <param name="delimiter">Replaces unsafe characters and separates the parts.</param>
        /// <param name="reserved">Names already taken by assigned files.</param>
        /// <param name="collisions">Element names that needed a reference number.</param>
        public static string[] Build(IList<string> elementNames, IList<string> references, string prefix,
            string delimiter, IEnumerable<string> reserved, List<string> collisions)
        {
            var taken = new HashSet<string>(reserved, StringComparer.OrdinalIgnoreCase);
            var names = new string[elementNames.Count];
            for (int i = 0; i < names.Length; i++)
            {
                string safeName = MakeSafe(elementNames[i], delimiter);
                if (safeName.Length == 0) safeName = MakeSafe(references[i].TrimStart('='), delimiter);
                names[i] = string.IsNullOrEmpty(prefix) ? safeName : prefix + delimiter + safeName;
            }

            // Windows file names are not case-sensitive.
            var shared = new HashSet<string>(
                names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > 1 || taken.Contains(g.Key)).Select(g => g.Key),
                StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<string>(names.Where(n => !shared.Contains(n)).Concat(taken), StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < names.Length; i++)
            {
                if (!shared.Contains(names[i])) continue;

                collisions.Add(elementNames[i]);
                string withReference = names[i] + delimiter + MakeSafe(references[i].TrimStart('='), delimiter);
                string unique = withReference;
                for (int n = 2; !used.Add(unique); n++) unique = withReference + delimiter + n;
                names[i] = unique;
            }

            return names;
        }

        /// <summary>File name set from PML: without folder and without .rvm or .txt; unsafe characters replaced.</summary>
        public static string FromAssigned(string fileName, string delimiter)
        {
            string name = fileName.Trim();
            name = name.Substring(name.LastIndexOfAny(new[] { '\\', '/' }) + 1);
            foreach (string extension in new[] { ".rvm", ".txt" })
                if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    name = name.Substring(0, name.Length - extension.Length);
                    break;
                }
            name = UnsafeCharacters.Replace(name, delimiter).Trim();
            if (name.Length == 0) throw new ArgumentException("'" + fileName + "' is not a valid output file name.");
            return name;
        }

        private static string MakeSafe(string name, string delimiter)
        {
            string safeName = UnsafeCharacters.Replace(name, delimiter);
            return safeName.StartsWith(delimiter, StringComparison.Ordinal) ? safeName.Substring(delimiter.Length) : safeName;
        }
    }
}
