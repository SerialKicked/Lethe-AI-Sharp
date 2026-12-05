using System.IO;

namespace LetheAISharp
{
    /// <summary>
    /// File writing helpers.
    /// </summary>
    internal static class FileTools
    {
        /// <summary>
        /// Writes text to a file atomically: the content goes to a temporary sibling file first,
        /// which then replaces the target. A crash or power loss mid-write can never leave the
        /// live file truncated or empty (the old content stays in place until the new one is complete).
        /// </summary>
        public static void WriteAllTextAtomic(string path, string content)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, true);
        }
    }
}
