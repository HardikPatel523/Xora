using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Xora.Environment
{
    /// <summary>
    /// Discovers the active D365 F&amp;O development configuration.
    /// <para>Legacy (verified on PU73 VM): HKCU\Software\Microsoft\Dynamics\AX7\Development\Configurations
    /// <c>CurrentConfig</c> names a value holding the path of <c>DynamicsDevConfig.xml</c>.</para>
    /// <para>UDE (not yet validated): <c>CurrentMetadataConfig</c> / <c>%LOCALAPPDATA%\Microsoft\Dynamics365\XPPConfig\*.json</c>.
    /// The JSON layout is undocumented; keys are read leniently.</para>
    /// </summary>
    public static class EnvironmentDetector
    {
        private const string ConfigurationsKey = @"Software\Microsoft\Dynamics\AX7\Development\Configurations";

        private static readonly string[] LegacyPackageRootCandidates =
        {
            @"C:\AOSService\PackagesLocalDirectory",
            @"K:\AosService\PackagesLocalDirectory",
            @"J:\AosService\PackagesLocalDirectory",
        };

        private static readonly string[] WebConfigCandidates =
        {
            @"C:\AOSService\webroot\web.config",
            @"K:\AosService\webroot\web.config",
            @"J:\AosService\webroot\web.config",
        };

        public static DevelopmentEnvironment Detect(EnvironmentOverrides overrides = null)
        {
            var env = new DevelopmentEnvironment();
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(ConfigurationsKey))
                {
                    var udeConfig = key?.GetValue("CurrentMetadataConfig") as string;
                    var currentName = key?.GetValue("CurrentConfig") as string;
                    var legacyPath = string.IsNullOrEmpty(currentName) ? null : key.GetValue(currentName) as string;

                    if (!string.IsNullOrEmpty(udeConfig) && File.Exists(udeConfig))
                    {
                        ReadUdeConfig(env, udeConfig);
                    }
                    else if (!string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath))
                    {
                        env.ConfigurationName = currentName;
                        ReadLegacyConfig(env, legacyPath, WebConfigCandidates, LegacyPackageRootCandidates);
                    }
                    else
                    {
                        var udeFolder = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Dynamics365\XPPConfig");
                        var json = Directory.Exists(udeFolder) ? Directory.GetFiles(udeFolder, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
                        if (json != null)
                        {
                            env.Notes.Add("No current configuration in the registry; using the most recent XPPConfig file.");
                            ReadUdeConfig(env, json);
                        }
                        else
                        {
                            env.Notes.Add("No D365 development configuration found in the registry.");
                            AddExisting(env, LegacyPackageRootCandidates);
                        }
                    }
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                env.Notes.Add("Environment discovery failed: " + ex.Message);
            }

            ApplyOverrides(env, overrides);
            return env;
        }

        /// <summary>Reads a legacy DynamicsDevConfig.xml. Public for tests.</summary>
        public static void ReadLegacyConfig(DevelopmentEnvironment env, string configFile, IEnumerable<string> webConfigs, IEnumerable<string> packageRootCandidates)
        {
            env.Kind = EnvironmentKind.Legacy;
            env.ConfigurationFile = configFile;
            var doc = XDocument.Load(configFile);
            string Value(string name) => doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value?.Trim();

            env.XRefDatabase = Value("CrossReferencesDatabaseName");
            env.XRefServer = Value("CrossReferencesDbServerName");

            foreach (var webConfig in webConfigs.Where(File.Exists))
            {
                var root = ReadAppSetting(webConfig, "Aos.PackageDirectory") ?? ReadAppSetting(webConfig, "Aos.MetadataDirectory");
                if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                {
                    AddRoot(env, root);
                    env.Notes.Add("Metadata root from " + webConfig);
                    break;
                }
            }

            if (env.MetadataRoots.Count == 0)
            {
                AddExisting(env, packageRootCandidates);
            }
        }

        /// <summary>Reads a UDE XPPConfig JSON file. Public for tests.</summary>
        public static void ReadUdeConfig(DevelopmentEnvironment env, string jsonFile)
        {
            env.Kind = EnvironmentKind.UnifiedDeveloperExperience;
            env.ConfigurationFile = jsonFile;
            var name = Path.GetFileNameWithoutExtension(jsonFile);
            var underscore = name.IndexOf('_');
            env.ConfigurationName = underscore > 0 ? name.Substring(0, underscore) : name;
            env.Notes.Add("UDE configuration detected. UDE support is implemented but not yet validated.");

            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            var json = serializer.DeserializeObject(File.ReadAllText(jsonFile)) as Dictionary<string, object>;
            if (json == null)
            {
                env.Notes.Add("XPPConfig file is not a JSON object.");
                return;
            }

            env.XRefDatabase = FindString(json, "CrossReferencesDatabaseName");
            env.XRefServer = FindString(json, "CrossReferencesDbServerName");

            // Custom metadata first, then reference metadata (system PackagesLocalDirectory, ISV folders).
            AddRoot(env, FindString(json, "ModelStoreFolder"));
            foreach (var pair in json)
            {
                if (pair.Key.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    (pair.Key.IndexOf("Path", StringComparison.OrdinalIgnoreCase) >= 0 || pair.Key.IndexOf("Folder", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    foreach (var value in Flatten(pair.Value))
                    {
                        AddRoot(env, value);
                    }
                }
            }

            AddRoot(env, FindString(json, "FrameworkDirectory"));
        }

        public static void ApplyOverrides(DevelopmentEnvironment env, EnvironmentOverrides overrides)
        {
            if (overrides == null)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(overrides.XRefServer))
            {
                env.XRefServer = overrides.XRefServer.Trim();
                env.Notes.Add("Cross-reference server overridden in Xora options.");
            }

            if (!string.IsNullOrWhiteSpace(overrides.XRefDatabase))
            {
                env.XRefDatabase = overrides.XRefDatabase.Trim();
                env.Notes.Add("Cross-reference database overridden in Xora options.");
            }

            if (!string.IsNullOrWhiteSpace(overrides.MetadataRoots))
            {
                env.MetadataRoots.Clear();
                foreach (var root in overrides.MetadataRoots.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    AddRoot(env, root.Trim());
                }

                env.Notes.Add("Metadata roots overridden in Xora options.");
            }
        }

        private static string ReadAppSetting(string webConfig, string key)
        {
            try
            {
                var doc = XDocument.Load(webConfig);
                return doc.Descendants("add")
                    .FirstOrDefault(e => string.Equals((string)e.Attribute("key"), key, StringComparison.OrdinalIgnoreCase))
                    ?.Attribute("value")?.Value;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string FindString(Dictionary<string, object> json, string key)
        {
            var pair = json.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
            return pair.Value as string;
        }

        private static IEnumerable<string> Flatten(object value)
        {
            if (value is string s)
            {
                foreach (var part in s.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    yield return part.Trim();
                }
            }
            else if (value is IEnumerable list)
            {
                foreach (var item in list)
                {
                    if (item is string text)
                    {
                        yield return text;
                    }
                }
            }
        }

        private static void AddExisting(DevelopmentEnvironment env, IEnumerable<string> candidates)
        {
            foreach (var candidate in candidates)
            {
                if (Directory.Exists(candidate))
                {
                    AddRoot(env, candidate);
                }
            }
        }

        private static void AddRoot(DevelopmentEnvironment env, string root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            root = System.Environment.ExpandEnvironmentVariables(root.Trim()).TrimEnd('\\');
            if (!Directory.Exists(root))
            {
                env.Notes.Add("Metadata folder not found: " + root);
                return;
            }

            if (!env.MetadataRoots.Contains(root, StringComparer.OrdinalIgnoreCase))
            {
                env.MetadataRoots.Add(root);
            }
        }
    }
}
