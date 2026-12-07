using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;

using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Serialization;

using Xunit;

namespace CreatioHelper.Tests.Sync;

public class ConfigXmlMapperTests
{
    private static string Marker(string name) => name + "-value";

    [Fact]
    public void MapperWritesWhatTheXmlSerializerWrote()
    {
        var config = Populated();

        var legacy = Flatten(SerializeWithXmlSerializer(config));
        var mapped = Flatten(ConfigXmlMapper.Write(config));

        var missing = legacy.Except(mapped).ToList();
        var extra = mapped.Except(legacy).ToList();

        Assert.True(missing.Count == 0, "Lost by the mapper: " + string.Join(", ", missing));
        Assert.True(extra.Count == 0, "Added by the mapper: " + string.Join(", ", extra));
    }

    [Fact]
    public void MapperReadsWhatTheXmlSerializerWrote()
    {
        var config = Populated();

        var fromLegacy = ConfigXmlMapper.Read(SerializeWithXmlSerializer(config));

        Assert.Equal(Flatten(ConfigXmlMapper.Write(config)), Flatten(ConfigXmlMapper.Write(fromLegacy)));
    }

    [Fact]
    public void WriteReadWriteIsStable()
    {
        var config = Populated();

        var first = ConfigXmlMapper.Write(config);
        var second = ConfigXmlMapper.Write(ConfigXmlMapper.Read(first));

        Assert.Equal(first.ToString(), second.ToString());
    }

    [Fact]
    public void EveryDeclaredNameIsWritten()
    {
        var written = Flatten(ConfigXmlMapper.Write(Populated()))
            .SelectMany(entry => entry.Split('=', 2)[0].Split('/'))
            .Select(segment => segment.TrimStart('@'))
            .Select(segment => segment.Contains('[') ? segment[..segment.IndexOf('[')] : segment)
            .ToHashSet(StringComparer.Ordinal);

        var declared = typeof(ConfigXml).Assembly.GetTypes()
            .Where(t => t.Name.StartsWith("ConfigXml", StringComparison.Ordinal))
            .SelectMany(t => t.GetProperties())
            .SelectMany(p => new[]
            {
                p.GetCustomAttributes(typeof(XmlElementAttribute), false).Cast<XmlElementAttribute>().Select(a => a.ElementName),
                p.GetCustomAttributes(typeof(XmlAttributeAttribute), false).Cast<XmlAttributeAttribute>().Select(a => a.AttributeName)
            })
            .SelectMany(names => names)
            .Where(name => !string.IsNullOrEmpty(name))
            .ToHashSet(StringComparer.Ordinal);

        var forgotten = declared.Except(written).ToList();

        Assert.True(forgotten.Count == 0, "Declared in the model but never written: " + string.Join(", ", forgotten));
    }

    private static XElement SerializeWithXmlSerializer(ConfigXml config)
    {
        var serializer = new XmlSerializer(typeof(ConfigXml));
        var namespaces = new XmlSerializerNamespaces();
        namespaces.Add("", "");

        var builder = new StringBuilder();
        using (var writer = XmlWriter.Create(builder, new XmlWriterSettings { Indent = true, OmitXmlDeclaration = true }))
        {
            serializer.Serialize(writer, config, namespaces);
        }

        return XDocument.Parse(builder.ToString()).Root!;
    }

    private static List<string> Flatten(XElement root)
    {
        var entries = new List<string>();
        Walk(root, root.Name.LocalName, entries);
        entries.Sort(StringComparer.Ordinal);
        return entries;
    }

    private static void Walk(XElement element, string path, List<string> entries)
    {
        foreach (var attribute in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
        {
            entries.Add($"{path}/@{attribute.Name.LocalName}={attribute.Value}");
        }

        var children = element.Elements().ToList();
        if (children.Count == 0)
        {
            entries.Add($"{path}={element.Value}");
            return;
        }

        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var child in children)
        {
            var name = child.Name.LocalName;
            index.TryGetValue(name, out var position);
            index[name] = position + 1;
            Walk(child, $"{path}/{name}[{position}]", entries);
        }
    }

    private static ConfigXml Populated()
    {
        var folder = new ConfigXmlFolder
        {
            Id = "docs",
            Label = "Documents",
            Path = @"C:\Sync\Documents",
            Type = "sendonly",
            RescanIntervalS = 120,
            FsWatcherEnabled = false,
            FsWatcherDelayS = 7,
            FsWatcherTimeoutS = 3,
            IgnorePerms = true,
            AutoNormalize = false,
            FilesystemType = "fake",
            Copiers = 2,
            PullerMaxPendingKiB = 64,
            Hashers = 3,
            Order = "alphabetic",
            IgnoreDelete = true,
            ScanProgressIntervalS = 9,
            PullerPauseS = 4,
            PullerDelayS = 5,
            MaxConflicts = 1,
            DisableSparseFiles = true,
            DisableTempIndexes = true,
            WeakHashThresholdPct = 55,
            Paused = true,
            MarkerName = ".marker",
            CopyOwnershipFromParent = true,
            ModTimeWindowS = 6,
            MaxConcurrentWrites = 8,
            DisableFsync = true,
            BlockPullOrder = "inOrder",
            CopyRangeMethod = "copy_file_range",
            CaseSensitiveFS = true,
            JunctionsAsDirs = true,
            SyncOwnership = true,
            SendOwnership = true,
            SyncXattrs = true,
            SendXattrs = true,
            MinDiskFree = new ConfigXmlMinDiskFree { Unit = "MB", Value = 2.5 },
            XattrFilter = new ConfigXmlXattrFilter { MaxSingleEntrySize = 11, MaxTotalSize = 22 },
            Versioning = new ConfigXmlVersioning
            {
                Type = "staggered",
                CleanupIntervalS = 77,
                FsPath = @"C:\Sync\.versions",
                FsType = "fake",
                Params = { new ConfigXmlParam { Key = "maxAge", Val = "31536000" } }
            }
        };

        folder.Devices.Add(new ConfigXmlFolderDevice
        {
            Id = "DEV-1",
            IntroducedBy = "DEV-2",
            EncryptionPassword = Marker("encryption")
        });

        var device = new ConfigXmlDevice
        {
            Id = "DEV-1",
            Name = "junior",
            Compression = "always",
            Introducer = true,
            SkipIntroductionRemovals = true,
            IntroducedBy = "DEV-2",
            Paused = true,
            AutoAcceptFolders = true,
            MaxSendKbps = 100,
            MaxRecvKbps = 200,
            MaxRequestKiB = 300,
            Untrusted = true,
            RemoteGUIPort = 8385,
            CertificateName = "cert",
            NumConnections = 4,
            Addresses = { "tcp://192.168.1.43:22000", "dynamic" },
            IgnoredFolders = { new ConfigXmlIgnoredFolder { Id = "old", Label = "Old", Time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) } }
        };

        return new ConfigXml
        {
            Version = 51,
            Folders = { folder },
            Devices = { device },
            Gui = new ConfigXmlGui
            {
                Enabled = false,
                Tls = true,
                Debugging = true,
                SendBasicAuthPrompt = true,
                Address = "0.0.0.0:8384",
                User = "admin",
                Password = Marker("gui"),
                MetricsWithoutAuth = true,
                ApiKey = Marker("api"),
                Theme = "dark",
                Language = "ru",
                UnackedNotificationIds = { "n1", "n2" },
                InsecureAdminAccess = true,
                InsecureSkipHostcheck = true,
                InsecureAllowFrameLoading = true
            },
            Ldap = new ConfigXmlLdap
            {
                Address = "ldap://example",
                BindDN = "cn=%s",
                Transport = "tls",
                InsecureSkipVerify = true,
                SearchBaseDN = "dc=example",
                SearchFilter = "(uid=%s)"
            },
            Options = new ConfigXmlOptions
            {
                ListenAddresses = { "tcp://0.0.0.0:22000", "quic://0.0.0.0:22000" },
                GlobalAnnounceServers = { "default" },
                GlobalAnnounceEnabled = false,
                LocalAnnounceEnabled = false,
                LocalAnnouncePort = 21028,
                LocalAnnounceMCAddr = "[ff12::8385]:21028",
                MaxSendKbps = 11,
                MaxRecvKbps = 12,
                ReconnectionIntervalS = 13,
                RelaysEnabled = false,
                RelayReconnectIntervalM = 14,
                StartBrowser = false,
                NatEnabled = false,
                NatLeaseMinutes = 15,
                NatRenewalMinutes = 16,
                NatTimeoutSeconds = 17,
                UrAccepted = 1,
                UrSeen = 2,
                UrUniqueId = "uid",
                UrURL = "https://ur",
                UrPostInsecurely = true,
                UrInitialDelayS = 18,
                AutoUpgradeIntervalH = 19,
                UpgradeToPreReleases = true,
                KeepTemporariesH = 20,
                CacheIgnoredFiles = true,
                ProgressUpdateIntervalS = 21,
                LimitBandwidthInLan = true,
                MinHomeDiskFree = new ConfigXmlMinDiskFree { Unit = "GB", Value = 3 },
                ReleasesURL = "https://releases",
                OverwriteRemoteDeviceNamesOnConnect = true,
                TempIndexMinBlocks = 22,
                TrafficClass = 23,
                SetLowPriority = true,
                MaxFolderConcurrency = 24,
                CrashReportingURL = "https://crash",
                CrashReportingEnabled = true,
                StunKeepaliveStartS = 25,
                StunKeepaliveMinS = 26,
                StunServers = { "stun://a", "stun://b" },
                MaxConcurrentIncomingRequestKiB = 27,
                AnnounceLANAddresses = false,
                SendFullIndexOnUpgrade = true,
                AuditEnabled = true,
                AuditFile = "audit.log",
                ConnectionLimitEnough = 28,
                ConnectionLimitMax = 29,
                ConnectionPriorityTcpLan = 31,
                ConnectionPriorityQuicLan = 32,
                ConnectionPriorityTcpWan = 33,
                ConnectionPriorityQuicWan = 34,
                ConnectionPriorityRelay = 35,
                ConnectionPriorityUpgradeThreshold = 36,
                UnackedNotificationIds = { "o1" },
                AlwaysLocalNets = { "192.168.1.0/24" },
                FeatureFlags = { "flagA" },
                InsecureAllowOldTLSVersions = true,
                DatabaseTuning = "small",
                MaxConcurrentScans = 37
            },
            RemoteIgnoredDevices = new ConfigXmlRemoteIgnoredDevices
            {
                Devices =
                {
                    new ConfigXmlIgnoredDevice
                    {
                        Id = "DEV-9",
                        Name = "stranger",
                        Time = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc),
                        Address = "tcp://10.0.0.9:22000"
                    }
                }
            },
            Defaults = new ConfigXmlDefaults
            {
                Folder = new ConfigXmlFolder { Id = "default", Label = "Default", Path = @"C:\Sync" },
                Device = new ConfigXmlDevice { Id = "DEV-0", Name = "default" },
                Ignores = new ConfigXmlIgnores { Lines = { "(?d).DS_Store", "*.tmp" } }
            }
        };
    }
}
