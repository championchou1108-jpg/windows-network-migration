using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace OpenAIProxyMonitor
{
    internal sealed class ProbeSubscription
    {
        public string Id, Name, Path;
    }

    internal sealed class ProbeSubscriptions
    {
        private static readonly Regex ProfileId = new Regex(@"^ {2}-\s+id:\s*['""]?(?<id>[a-zA-Z0-9_-]+)['""]?\s*$");
        private static readonly Regex ProfileName = new Regex(@"^ {4}name:\s*(?<name>.+)$");
        internal static readonly string DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "mihomo-party");
        public ProbeSubscription[] Items;
        public string Key;

        public static ProbeSubscriptions Read()
        {
            var items = new List<ProbeSubscription>();
            ProbeSubscription current = null;
            using (var input = new FileStream(Path.Combine(DirectoryPath, "profile.yaml"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(input))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var id = ProfileId.Match(line);
                    if (id.Success)
                    {
                        var value = id.Groups["id"].Value;
                        current = new ProbeSubscription { Id = value, Name = value, Path = Path.Combine(DirectoryPath, "profiles", value + ".yaml") };
                        items.Add(current);
                    }
                    else if (current != null)
                    {
                        var name = ProfileName.Match(line);
                        if (name.Success) current.Name = name.Groups["name"].Value.Trim().Trim('\'', '"');
                    }
                }
            }
            var profiles = items.GroupBy(x => x.Id, StringComparer.Ordinal).Select(g => g.First()).OrderBy(x => x.Id).ToArray();
            var key = string.Join("\n", profiles.Select(item => item.Id + "|" + item.Name + "|" +
                File.GetLastWriteTimeUtc(item.Path).Ticks.ToString(CultureInfo.InvariantCulture)));
            return new ProbeSubscriptions { Items = profiles, Key = RankingStore.Key(key) };
        }
    }
}
