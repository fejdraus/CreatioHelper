using System.Globalization;
using System.Xml;
using System.Xml.Linq;

using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Domain.Serialization;

public static class ConfigXmlMapper
{
    public static ConfigXml Read(XElement root)
    {
        if (root.Name.LocalName != "configuration" || root.Name.NamespaceName.Length > 0)
        {
            throw new FormatException($"the root of this file is <{root.Name}>, and the configuration this reads is written as an unqualified <configuration> element: reading it as one would drop every folder and device it holds, and saving would put defaults in their place");
        }

        var config = new ConfigXml
        {
            Version = AttrInt(root, "version", 51),
            Gui = root.Element("gui") is { } gui ? ReadGui(gui) : new ConfigXmlGui(),
            Options = root.Element("options") is { } options ? ReadOptions(options) : new ConfigXmlOptions(),
            Ldap = root.Element("ldap") is { } ldap ? ReadLdap(ldap) : null,
            RemoteIgnoredDevices = root.Element("remoteIgnoredDevices") is { } ignored ? ReadRemoteIgnoredDevices(ignored) : null,
            Defaults = root.Element("defaults") is { } defaults ? ReadDefaults(defaults) : null
        };

        foreach (var folder in root.Elements("folder"))
        {
            config.Folders.Add(ReadFolder(folder));
        }

        foreach (var device in root.Elements("device"))
        {
            config.Devices.Add(ReadDevice(device));
        }

        return config;
    }

    public static XElement Write(ConfigXml config)
    {
        var root = new XElement("configuration", new XAttribute("version", config.Version));

        foreach (var folder in config.Folders)
        {
            root.Add(WriteFolder("folder", folder));
        }

        foreach (var device in config.Devices)
        {
            root.Add(WriteDevice("device", device));
        }

        root.Add(WriteGui(config.Gui));

        if (config.Ldap != null)
        {
            root.Add(WriteLdap(config.Ldap));
        }

        root.Add(WriteOptions(config.Options));

        if (config.RemoteIgnoredDevices != null)
        {
            root.Add(WriteRemoteIgnoredDevices(config.RemoteIgnoredDevices));
        }

        if (config.Defaults != null)
        {
            root.Add(WriteDefaults(config.Defaults));
        }

        return root;
    }

    private static ConfigXmlFolder ReadFolder(XElement e)
    {
        var folder = new ConfigXmlFolder
        {
            Id = AttrString(e, "id", string.Empty),
            Label = AttrString(e, "label", string.Empty),
            Path = AttrString(e, "path", string.Empty),
            Type = AttrString(e, "type", "sendreceive"),
            RescanIntervalS = AttrInt(e, "rescanIntervalS", 3600),
            FsWatcherEnabled = AttrBool(e, "fsWatcherEnabled", true),
            FsWatcherDelayS = AttrInt(e, "fsWatcherDelayS", 10),
            FsWatcherTimeoutS = AttrInt(e, "fsWatcherTimeoutS", 0),
            IgnorePerms = AttrBool(e, "ignorePerms", false),
            AutoNormalize = AttrBool(e, "autoNormalize", true),
            FilesystemType = ElemString(e, "filesystemType", "basic"),
            MinDiskFree = e.Element("minDiskFree") is { } minDiskFree ? ReadMinDiskFree(minDiskFree) : new ConfigXmlMinDiskFree(),
            Versioning = e.Element("versioning") is { } versioning ? ReadVersioning(versioning) : null,
            Copiers = ElemInt(e, "copiers", 0),
            PullerMaxPendingKiB = ElemInt(e, "pullerMaxPendingKiB", 0),
            Hashers = ElemInt(e, "hashers", 0),
            Order = ElemString(e, "order", "random"),
            IgnoreDelete = ElemBool(e, "ignoreDelete", false),
            ScanProgressIntervalS = ElemInt(e, "scanProgressIntervalS", 0),
            PullerPauseS = ElemInt(e, "pullerPauseS", 0),
            PullerDelayS = ElemInt(e, "pullerDelayS", 1),
            MaxConflicts = ElemInt(e, "maxConflicts", 10),
            DisableSparseFiles = ElemBool(e, "disableSparseFiles", false),
            DisableTempIndexes = ElemBool(e, "disableTempIndexes", false),
            WeakHashThresholdPct = ElemInt(e, "weakHashThresholdPct", 25),
            Paused = ElemBool(e, "paused", false),
            MarkerName = ElemString(e, "markerName", ".stfolder"),
            CopyOwnershipFromParent = ElemBool(e, "copyOwnershipFromParent", false),
            ModTimeWindowS = ElemInt(e, "modTimeWindowS", 0),
            MaxConcurrentWrites = ElemInt(e, "maxConcurrentWrites", 16),
            DisableFsync = ElemBool(e, "disableFsync", false),
            BlockPullOrder = ElemString(e, "blockPullOrder", "standard"),
            CopyRangeMethod = ElemString(e, "copyRangeMethod", "standard"),
            CaseSensitiveFS = ElemBool(e, "caseSensitiveFS", false),
            JunctionsAsDirs = ElemBool(e, "junctionsAsDirs", false),
            SyncOwnership = ElemBool(e, "syncOwnership", false),
            SendOwnership = ElemBool(e, "sendOwnership", false),
            SyncXattrs = ElemBool(e, "syncXattrs", false),
            SendXattrs = ElemBool(e, "sendXattrs", false),
            XattrFilter = e.Element("xattrFilter") is { } xattrFilter ? ReadXattrFilter(xattrFilter) : new ConfigXmlXattrFilter()
        };

        foreach (var device in e.Elements("device"))
        {
            folder.Devices.Add(new ConfigXmlFolderDevice
            {
                Id = AttrString(device, "id", string.Empty),
                IntroducedBy = AttrString(device, "introducedBy", string.Empty),
                EncryptionPassword = ElemString(device, "encryptionPassword", string.Empty)
            });
        }

        return folder;
    }

    private static XElement WriteFolder(string name, ConfigXmlFolder f)
    {
        var e = new XElement(name,
            new XAttribute("id", f.Id),
            new XAttribute("label", f.Label),
            new XAttribute("path", f.Path),
            new XAttribute("type", f.Type),
            new XAttribute("rescanIntervalS", Text(f.RescanIntervalS)),
            new XAttribute("fsWatcherEnabled", Text(f.FsWatcherEnabled)),
            new XAttribute("fsWatcherDelayS", Text(f.FsWatcherDelayS)),
            new XAttribute("fsWatcherTimeoutS", Text(f.FsWatcherTimeoutS)),
            new XAttribute("ignorePerms", Text(f.IgnorePerms)),
            new XAttribute("autoNormalize", Text(f.AutoNormalize)));

        e.Add(new XElement("filesystemType", f.FilesystemType));

        foreach (var device in f.Devices)
        {
            e.Add(new XElement("device",
                new XAttribute("id", device.Id),
                new XAttribute("introducedBy", device.IntroducedBy),
                new XElement("encryptionPassword", device.EncryptionPassword)));
        }

        e.Add(WriteMinDiskFree("minDiskFree", f.MinDiskFree));

        if (f.Versioning != null)
        {
            e.Add(WriteVersioning(f.Versioning));
        }

        e.Add(new XElement("copiers", Text(f.Copiers)));
        e.Add(new XElement("pullerMaxPendingKiB", Text(f.PullerMaxPendingKiB)));
        e.Add(new XElement("hashers", Text(f.Hashers)));
        e.Add(new XElement("order", f.Order));
        e.Add(new XElement("ignoreDelete", Text(f.IgnoreDelete)));
        e.Add(new XElement("scanProgressIntervalS", Text(f.ScanProgressIntervalS)));
        e.Add(new XElement("pullerPauseS", Text(f.PullerPauseS)));
        e.Add(new XElement("pullerDelayS", Text(f.PullerDelayS)));
        e.Add(new XElement("maxConflicts", Text(f.MaxConflicts)));
        e.Add(new XElement("disableSparseFiles", Text(f.DisableSparseFiles)));
        e.Add(new XElement("disableTempIndexes", Text(f.DisableTempIndexes)));
        e.Add(new XElement("weakHashThresholdPct", Text(f.WeakHashThresholdPct)));
        e.Add(new XElement("paused", Text(f.Paused)));
        e.Add(new XElement("markerName", f.MarkerName));
        e.Add(new XElement("copyOwnershipFromParent", Text(f.CopyOwnershipFromParent)));
        e.Add(new XElement("modTimeWindowS", Text(f.ModTimeWindowS)));
        e.Add(new XElement("maxConcurrentWrites", Text(f.MaxConcurrentWrites)));
        e.Add(new XElement("disableFsync", Text(f.DisableFsync)));
        e.Add(new XElement("blockPullOrder", f.BlockPullOrder));
        e.Add(new XElement("copyRangeMethod", f.CopyRangeMethod));
        e.Add(new XElement("caseSensitiveFS", Text(f.CaseSensitiveFS)));
        e.Add(new XElement("junctionsAsDirs", Text(f.JunctionsAsDirs)));
        e.Add(new XElement("syncOwnership", Text(f.SyncOwnership)));
        e.Add(new XElement("sendOwnership", Text(f.SendOwnership)));
        e.Add(new XElement("syncXattrs", Text(f.SyncXattrs)));
        e.Add(new XElement("sendXattrs", Text(f.SendXattrs)));
        e.Add(new XElement("xattrFilter",
            new XElement("maxSingleEntrySize", Text(f.XattrFilter.MaxSingleEntrySize)),
            new XElement("maxTotalSize", Text(f.XattrFilter.MaxTotalSize))));

        return e;
    }

    private static ConfigXmlXattrFilter ReadXattrFilter(XElement e) => new()
    {
        MaxSingleEntrySize = ElemInt(e, "maxSingleEntrySize", 1024),
        MaxTotalSize = ElemInt(e, "maxTotalSize", 4096)
    };

    private static ConfigXmlMinDiskFree ReadMinDiskFree(XElement e) => new()
    {
        Unit = AttrString(e, "unit", "%"),
        Value = ParseTextDouble(e.Value, 1, $"<{e.Name.LocalName}>")
    };

    private static double ParseTextDouble(string? text, double fallback, string what)
    {
        return text is null || text.Trim().Length == 0 ? fallback : ParseDouble(text, fallback, what);
    }

    private static XElement WriteMinDiskFree(string name, ConfigXmlMinDiskFree value) =>
        new(name, new XAttribute("unit", value.Unit), Text(value.Value));

    private static ConfigXmlVersioning ReadVersioning(XElement e)
    {
        var versioning = new ConfigXmlVersioning
        {
            Type = AttrString(e, "type", string.Empty),
            CleanupIntervalS = ElemInt(e, "cleanupIntervalS", 3600),
            FsPath = ElemString(e, "fsPath", string.Empty),
            FsType = ElemString(e, "fsType", "basic")
        };

        foreach (var param in e.Elements("param"))
        {
            versioning.Params.Add(new ConfigXmlParam
            {
                Key = AttrString(param, "key", string.Empty),
                Val = AttrString(param, "val", string.Empty)
            });
        }

        return versioning;
    }

    private static XElement WriteVersioning(ConfigXmlVersioning v)
    {
        var e = new XElement("versioning",
            new XAttribute("type", v.Type),
            new XElement("cleanupIntervalS", Text(v.CleanupIntervalS)),
            new XElement("fsPath", v.FsPath),
            new XElement("fsType", v.FsType));

        foreach (var param in v.Params)
        {
            e.Add(new XElement("param", new XAttribute("key", param.Key), new XAttribute("val", param.Val)));
        }

        return e;
    }

    private static ConfigXmlDevice ReadDevice(XElement e)
    {
        var device = new ConfigXmlDevice
        {
            Id = AttrString(e, "id", string.Empty),
            Name = AttrString(e, "name", string.Empty),
            Compression = AttrString(e, "compression", "metadata"),
            Introducer = AttrBool(e, "introducer", false),
            SkipIntroductionRemovals = AttrBool(e, "skipIntroductionRemovals", false),
            IntroducedBy = AttrString(e, "introducedBy", string.Empty),
            Paused = ElemBool(e, "paused", false),
            AutoAcceptFolders = ElemBool(e, "autoAcceptFolders", false),
            MaxSendKbps = ElemInt(e, "maxSendKbps", 0),
            MaxRecvKbps = ElemInt(e, "maxRecvKbps", 0),
            MaxRequestKiB = ElemInt(e, "maxRequestKiB", 0),
            Untrusted = ElemBool(e, "untrusted", false),
            RemoteGUIPort = ElemInt(e, "remoteGUIPort", 0),
            CertificateName = ElemString(e, "certificateName", string.Empty),
            NumConnections = ElemInt(e, "numConnections", 0)
        };

        foreach (var address in e.Elements("address"))
        {
            device.Addresses.Add(address.Value);
        }

        foreach (var ignored in e.Elements("ignoredFolder"))
        {
            device.IgnoredFolders.Add(new ConfigXmlIgnoredFolder
            {
                Id = AttrString(ignored, "id", string.Empty),
                Label = AttrString(ignored, "label", string.Empty),
                Time = AttrDateTime(ignored, "time")
            });
        }

        return device;
    }

    private static XElement WriteDevice(string name, ConfigXmlDevice d)
    {
        var e = new XElement(name,
            new XAttribute("id", d.Id),
            new XAttribute("name", d.Name),
            new XAttribute("compression", d.Compression),
            new XAttribute("introducer", Text(d.Introducer)),
            new XAttribute("skipIntroductionRemovals", Text(d.SkipIntroductionRemovals)),
            new XAttribute("introducedBy", d.IntroducedBy));

        foreach (var address in d.Addresses)
        {
            e.Add(new XElement("address", address));
        }

        e.Add(new XElement("paused", Text(d.Paused)));
        e.Add(new XElement("autoAcceptFolders", Text(d.AutoAcceptFolders)));
        e.Add(new XElement("maxSendKbps", Text(d.MaxSendKbps)));
        e.Add(new XElement("maxRecvKbps", Text(d.MaxRecvKbps)));
        e.Add(new XElement("maxRequestKiB", Text(d.MaxRequestKiB)));
        e.Add(new XElement("untrusted", Text(d.Untrusted)));
        e.Add(new XElement("remoteGUIPort", Text(d.RemoteGUIPort)));
        e.Add(new XElement("certificateName", d.CertificateName));
        e.Add(new XElement("numConnections", Text(d.NumConnections)));

        foreach (var ignored in d.IgnoredFolders)
        {
            e.Add(new XElement("ignoredFolder",
                new XAttribute("id", ignored.Id),
                new XAttribute("label", ignored.Label),
                new XAttribute("time", Text(ignored.Time))));
        }

        return e;
    }

    private static ConfigXmlGui ReadGui(XElement e)
    {
        var gui = new ConfigXmlGui
        {
            Enabled = AttrBool(e, "enabled", true),
            Tls = AttrBool(e, "tls", false),
            Debugging = AttrBool(e, "debugging", false),
            SendBasicAuthPrompt = AttrBool(e, "sendBasicAuthPrompt", false),
            Address = ElemString(e, "address", "127.0.0.1:8384"),
            User = ElemString(e, "user", string.Empty),
            Password = ElemString(e, "password", string.Empty),
            MetricsWithoutAuth = ElemBool(e, "metricsWithoutAuth", false),
            ApiKey = ElemString(e, "apikey", string.Empty),
            Theme = ElemString(e, "theme", "default"),
            Language = ElemString(e, "language", string.Empty),
            InsecureAdminAccess = ElemBool(e, "insecureAdminAccess", false),
            InsecureSkipHostcheck = ElemBool(e, "insecureSkipHostcheck", false),
            InsecureAllowFrameLoading = ElemBool(e, "insecureAllowFrameLoading", false)
        };

        foreach (var id in e.Elements("unackedNotificationID"))
        {
            gui.UnackedNotificationIds.Add(id.Value);
        }

        return gui;
    }

    private static XElement WriteGui(ConfigXmlGui g)
    {
        var e = new XElement("gui",
            new XAttribute("enabled", Text(g.Enabled)),
            new XAttribute("tls", Text(g.Tls)),
            new XAttribute("debugging", Text(g.Debugging)),
            new XAttribute("sendBasicAuthPrompt", Text(g.SendBasicAuthPrompt)),
            new XElement("address", g.Address),
            new XElement("user", g.User),
            new XElement("password", g.Password),
            new XElement("metricsWithoutAuth", Text(g.MetricsWithoutAuth)),
            new XElement("apikey", g.ApiKey),
            new XElement("theme", g.Theme),
            new XElement("language", g.Language));

        foreach (var id in g.UnackedNotificationIds)
        {
            e.Add(new XElement("unackedNotificationID", id));
        }

        e.Add(new XElement("insecureAdminAccess", Text(g.InsecureAdminAccess)));
        e.Add(new XElement("insecureSkipHostcheck", Text(g.InsecureSkipHostcheck)));
        e.Add(new XElement("insecureAllowFrameLoading", Text(g.InsecureAllowFrameLoading)));

        return e;
    }

    private static ConfigXmlLdap ReadLdap(XElement e) => new()
    {
        Address = AttrString(e, "address", string.Empty),
        BindDN = AttrString(e, "bindDN", string.Empty),
        Transport = AttrString(e, "transport", "plain"),
        InsecureSkipVerify = AttrBool(e, "insecureSkipVerify", false),
        SearchBaseDN = AttrString(e, "searchBaseDN", string.Empty),
        SearchFilter = AttrString(e, "searchFilter", string.Empty)
    };

    private static XElement WriteLdap(ConfigXmlLdap l) =>
        new("ldap",
            new XAttribute("address", l.Address),
            new XAttribute("bindDN", l.BindDN),
            new XAttribute("transport", l.Transport),
            new XAttribute("insecureSkipVerify", Text(l.InsecureSkipVerify)),
            new XAttribute("searchBaseDN", l.SearchBaseDN),
            new XAttribute("searchFilter", l.SearchFilter));

    private static ConfigXmlOptions ReadOptions(XElement e)
    {
        var o = new ConfigXmlOptions
        {
            GlobalAnnounceEnabled = ElemBool(e, "globalAnnounceEnabled", true),
            LocalAnnounceEnabled = ElemBool(e, "localAnnounceEnabled", true),
            LocalAnnouncePort = ElemInt(e, "localAnnouncePort", 21027),
            LocalAnnounceMCAddr = ElemString(e, "localAnnounceMCAddr", "[ff12::8384]:21027"),
            MaxSendKbps = ElemInt(e, "maxSendKbps", 0),
            MaxRecvKbps = ElemInt(e, "maxRecvKbps", 0),
            ReconnectionIntervalS = ElemInt(e, "reconnectionIntervalS", 60),
            RelaysEnabled = ElemBool(e, "relaysEnabled", true),
            RelayReconnectIntervalM = ElemInt(e, "relayReconnectIntervalM", 10),
            StartBrowser = ElemBool(e, "startBrowser", true),
            NatEnabled = ElemBool(e, "natEnabled", true),
            NatLeaseMinutes = ElemInt(e, "natLeaseMinutes", 60),
            NatRenewalMinutes = ElemInt(e, "natRenewalMinutes", 30),
            NatTimeoutSeconds = ElemInt(e, "natTimeoutSeconds", 10),
            UrAccepted = ElemInt(e, "urAccepted", -1),
            UrSeen = ElemInt(e, "urSeen", 3),
            UrUniqueId = ElemString(e, "urUniqueID", string.Empty),
            UrURL = ElemString(e, "urURL", string.Empty),
            UrPostInsecurely = ElemBool(e, "urPostInsecurely", false),
            UrInitialDelayS = ElemInt(e, "urInitialDelayS", 1800),
            AutoUpgradeIntervalH = ElemInt(e, "autoUpgradeIntervalH", 12),
            UpgradeToPreReleases = ElemBool(e, "upgradeToPreReleases", false),
            KeepTemporariesH = ElemInt(e, "keepTemporariesH", 24),
            CacheIgnoredFiles = ElemBool(e, "cacheIgnoredFiles", false),
            ProgressUpdateIntervalS = ElemInt(e, "progressUpdateIntervalS", 5),
            LimitBandwidthInLan = ElemBool(e, "limitBandwidthInLan", false),
            MinHomeDiskFree = e.Element("minHomeDiskFree") is { } minHome ? ReadMinDiskFree(minHome) : new ConfigXmlMinDiskFree(),
            ReleasesURL = ElemString(e, "releasesURL", string.Empty),
            OverwriteRemoteDeviceNamesOnConnect = ElemBool(e, "overwriteRemoteDeviceNamesOnConnect", false),
            TempIndexMinBlocks = ElemInt(e, "tempIndexMinBlocks", 10),
            TrafficClass = ElemInt(e, "trafficClass", 0),
            SetLowPriority = ElemBool(e, "setLowPriority", false),
            MaxFolderConcurrency = ElemInt(e, "maxFolderConcurrency", 0),
            CrashReportingURL = ElemString(e, "crashReportingURL", string.Empty),
            CrashReportingEnabled = ElemBool(e, "crashReportingEnabled", false),
            StunKeepaliveStartS = ElemInt(e, "stunKeepaliveStartS", 180),
            StunKeepaliveMinS = ElemInt(e, "stunKeepaliveMinS", 20),
            MaxConcurrentIncomingRequestKiB = ElemInt(e, "maxConcurrentIncomingRequestKiB", 0),
            AnnounceLANAddresses = ElemBool(e, "announceLANAddresses", true),
            SendFullIndexOnUpgrade = ElemBool(e, "sendFullIndexOnUpgrade", false),
            AuditEnabled = ElemBool(e, "auditEnabled", false),
            AuditFile = ElemString(e, "auditFile", string.Empty),
            ConnectionLimitEnough = ElemInt(e, "connectionLimitEnough", 0),
            ConnectionLimitMax = ElemInt(e, "connectionLimitMax", 0),
            ConnectionPriorityTcpLan = ElemInt(e, "connectionPriorityTcpLan", 10),
            ConnectionPriorityQuicLan = ElemInt(e, "connectionPriorityQuicLan", 20),
            ConnectionPriorityTcpWan = ElemInt(e, "connectionPriorityTcpWan", 30),
            ConnectionPriorityQuicWan = ElemInt(e, "connectionPriorityQuicWan", 40),
            ConnectionPriorityRelay = ElemInt(e, "connectionPriorityRelay", 50),
            ConnectionPriorityUpgradeThreshold = ElemInt(e, "connectionPriorityUpgradeThreshold", 0),
            InsecureAllowOldTLSVersions = ElemBool(e, "insecureAllowOldTLSVersions", false),
            DatabaseTuning = ElemString(e, "databaseTuning", "auto"),
            MaxConcurrentScans = ElemInt(e, "maxConcurrentScans", 0)
        };

        ReadInto(e, "listenAddress", o.ListenAddresses);
        ReadInto(e, "globalAnnounceServer", o.GlobalAnnounceServers);
        ReadInto(e, "stunServer", o.StunServers);
        ReadInto(e, "unackedNotificationID", o.UnackedNotificationIds);
        ReadInto(e, "alwaysLocalNets", o.AlwaysLocalNets);
        ReadInto(e, "featureFlags", o.FeatureFlags);

        return o;
    }

    private static XElement WriteOptions(ConfigXmlOptions o)
    {
        var e = new XElement("options");

        WriteAll(e, "listenAddress", o.ListenAddresses);
        WriteAll(e, "globalAnnounceServer", o.GlobalAnnounceServers);

        e.Add(new XElement("globalAnnounceEnabled", Text(o.GlobalAnnounceEnabled)));
        e.Add(new XElement("localAnnounceEnabled", Text(o.LocalAnnounceEnabled)));
        e.Add(new XElement("localAnnouncePort", Text(o.LocalAnnouncePort)));
        e.Add(new XElement("localAnnounceMCAddr", o.LocalAnnounceMCAddr));
        e.Add(new XElement("maxSendKbps", Text(o.MaxSendKbps)));
        e.Add(new XElement("maxRecvKbps", Text(o.MaxRecvKbps)));
        e.Add(new XElement("reconnectionIntervalS", Text(o.ReconnectionIntervalS)));
        e.Add(new XElement("relaysEnabled", Text(o.RelaysEnabled)));
        e.Add(new XElement("relayReconnectIntervalM", Text(o.RelayReconnectIntervalM)));
        e.Add(new XElement("startBrowser", Text(o.StartBrowser)));
        e.Add(new XElement("natEnabled", Text(o.NatEnabled)));
        e.Add(new XElement("natLeaseMinutes", Text(o.NatLeaseMinutes)));
        e.Add(new XElement("natRenewalMinutes", Text(o.NatRenewalMinutes)));
        e.Add(new XElement("natTimeoutSeconds", Text(o.NatTimeoutSeconds)));
        e.Add(new XElement("urAccepted", Text(o.UrAccepted)));
        e.Add(new XElement("urSeen", Text(o.UrSeen)));
        e.Add(new XElement("urUniqueID", o.UrUniqueId));
        e.Add(new XElement("urURL", o.UrURL));
        e.Add(new XElement("urPostInsecurely", Text(o.UrPostInsecurely)));
        e.Add(new XElement("urInitialDelayS", Text(o.UrInitialDelayS)));
        e.Add(new XElement("autoUpgradeIntervalH", Text(o.AutoUpgradeIntervalH)));
        e.Add(new XElement("upgradeToPreReleases", Text(o.UpgradeToPreReleases)));
        e.Add(new XElement("keepTemporariesH", Text(o.KeepTemporariesH)));
        e.Add(new XElement("cacheIgnoredFiles", Text(o.CacheIgnoredFiles)));
        e.Add(new XElement("progressUpdateIntervalS", Text(o.ProgressUpdateIntervalS)));
        e.Add(new XElement("limitBandwidthInLan", Text(o.LimitBandwidthInLan)));
        e.Add(WriteMinDiskFree("minHomeDiskFree", o.MinHomeDiskFree));
        e.Add(new XElement("releasesURL", o.ReleasesURL));
        e.Add(new XElement("overwriteRemoteDeviceNamesOnConnect", Text(o.OverwriteRemoteDeviceNamesOnConnect)));
        e.Add(new XElement("tempIndexMinBlocks", Text(o.TempIndexMinBlocks)));
        e.Add(new XElement("trafficClass", Text(o.TrafficClass)));
        e.Add(new XElement("setLowPriority", Text(o.SetLowPriority)));
        e.Add(new XElement("maxFolderConcurrency", Text(o.MaxFolderConcurrency)));
        e.Add(new XElement("crashReportingURL", o.CrashReportingURL));
        e.Add(new XElement("crashReportingEnabled", Text(o.CrashReportingEnabled)));
        e.Add(new XElement("stunKeepaliveStartS", Text(o.StunKeepaliveStartS)));
        e.Add(new XElement("stunKeepaliveMinS", Text(o.StunKeepaliveMinS)));

        WriteAll(e, "stunServer", o.StunServers);

        e.Add(new XElement("maxConcurrentIncomingRequestKiB", Text(o.MaxConcurrentIncomingRequestKiB)));
        e.Add(new XElement("announceLANAddresses", Text(o.AnnounceLANAddresses)));
        e.Add(new XElement("sendFullIndexOnUpgrade", Text(o.SendFullIndexOnUpgrade)));
        e.Add(new XElement("auditEnabled", Text(o.AuditEnabled)));
        e.Add(new XElement("auditFile", o.AuditFile));
        e.Add(new XElement("connectionLimitEnough", Text(o.ConnectionLimitEnough)));
        e.Add(new XElement("connectionLimitMax", Text(o.ConnectionLimitMax)));
        e.Add(new XElement("connectionPriorityTcpLan", Text(o.ConnectionPriorityTcpLan)));
        e.Add(new XElement("connectionPriorityQuicLan", Text(o.ConnectionPriorityQuicLan)));
        e.Add(new XElement("connectionPriorityTcpWan", Text(o.ConnectionPriorityTcpWan)));
        e.Add(new XElement("connectionPriorityQuicWan", Text(o.ConnectionPriorityQuicWan)));
        e.Add(new XElement("connectionPriorityRelay", Text(o.ConnectionPriorityRelay)));
        e.Add(new XElement("connectionPriorityUpgradeThreshold", Text(o.ConnectionPriorityUpgradeThreshold)));

        WriteAll(e, "unackedNotificationID", o.UnackedNotificationIds);
        WriteAll(e, "alwaysLocalNets", o.AlwaysLocalNets);
        WriteAll(e, "featureFlags", o.FeatureFlags);

        e.Add(new XElement("insecureAllowOldTLSVersions", Text(o.InsecureAllowOldTLSVersions)));
        e.Add(new XElement("databaseTuning", o.DatabaseTuning));
        e.Add(new XElement("maxConcurrentScans", Text(o.MaxConcurrentScans)));

        return e;
    }

    private static ConfigXmlRemoteIgnoredDevices ReadRemoteIgnoredDevices(XElement e)
    {
        var ignored = new ConfigXmlRemoteIgnoredDevices();

        foreach (var device in e.Elements("device"))
        {
            ignored.Devices.Add(new ConfigXmlIgnoredDevice
            {
                Id = AttrString(device, "id", string.Empty),
                Name = AttrString(device, "name", string.Empty),
                Time = AttrDateTime(device, "time"),
                Address = AttrString(device, "address", string.Empty)
            });
        }

        return ignored;
    }

    private static XElement WriteRemoteIgnoredDevices(ConfigXmlRemoteIgnoredDevices r)
    {
        var e = new XElement("remoteIgnoredDevices");

        foreach (var device in r.Devices)
        {
            e.Add(new XElement("device",
                new XAttribute("id", device.Id),
                new XAttribute("name", device.Name),
                new XAttribute("time", Text(device.Time)),
                new XAttribute("address", device.Address)));
        }

        return e;
    }

    private static ConfigXmlDefaults ReadDefaults(XElement e)
    {
        var defaults = new ConfigXmlDefaults
        {
            Folder = e.Element("folder") is { } folder ? ReadFolder(folder) : null,
            Device = e.Element("device") is { } device ? ReadDevice(device) : null
        };

        if (e.Element("ignores") is { } ignores)
        {
            defaults.Ignores = new ConfigXmlIgnores();
            ReadInto(ignores, "line", defaults.Ignores.Lines);
        }

        return defaults;
    }

    private static XElement WriteDefaults(ConfigXmlDefaults d)
    {
        var e = new XElement("defaults");

        if (d.Folder != null)
        {
            e.Add(WriteFolder("folder", d.Folder));
        }

        if (d.Device != null)
        {
            e.Add(WriteDevice("device", d.Device));
        }

        if (d.Ignores != null)
        {
            var ignores = new XElement("ignores");
            WriteAll(ignores, "line", d.Ignores.Lines);
            e.Add(ignores);
        }

        return e;
    }

    private static void ReadInto(XElement parent, string name, List<string> target)
    {
        foreach (var item in parent.Elements(name))
        {
            target.Add(item.Value);
        }
    }

    private static void WriteAll(XElement parent, string name, List<string> values)
    {
        foreach (var value in values)
        {
            parent.Add(new XElement(name, value));
        }
    }

    private static string AttrString(XElement e, string name, string fallback) =>
        e.Attribute(name)?.Value ?? fallback;

    private static int AttrInt(XElement e, string name, int fallback) =>
        ParseInt(e.Attribute(name)?.Value, fallback, $"the {name} attribute of <{e.Name.LocalName}>");

    private static bool AttrBool(XElement e, string name, bool fallback) =>
        ParseBool(e.Attribute(name)?.Value, fallback, $"the {name} attribute of <{e.Name.LocalName}>");

    private static DateTime AttrDateTime(XElement e, string name)
    {
        var text = e.Attribute(name)?.Value;
        if (text is null)
        {
            return default;
        }

        if (text.Trim().Length == 0)
        {
            throw new FormatException($"the {name} attribute of <{e.Name.LocalName}> is there but empty, and an empty value is not the same as a missing one");
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value
            : throw new FormatException($"the {name} attribute of <{e.Name.LocalName}> holds \"{text}\", which is not a date and time");
    }

    private static string ElemString(XElement e, string name, string fallback) =>
        e.Element(name)?.Value ?? fallback;

    private static int ElemInt(XElement e, string name, int fallback) =>
        ParseInt(e.Element(name)?.Value, fallback, $"<{name}>");

    private static bool ElemBool(XElement e, string name, bool fallback) =>
        ParseBool(e.Element(name)?.Value, fallback, $"<{name}>");

    private static int ParseInt(string? text, int fallback, string what)
    {
        if (text is null)
        {
            return fallback;
        }

        if (text.Trim().Length == 0)
        {
            throw new FormatException($"{what} is there but empty, and an empty value is not the same as a missing one");
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new FormatException($"{what} holds \"{text}\", which is not a whole number");
    }

    private static double ParseDouble(string? text, double fallback, string what)
    {
        if (text is null)
        {
            return fallback;
        }

        if (text.Trim().Length == 0)
        {
            throw new FormatException($"{what} is there but empty, and an empty value is not the same as a missing one");
        }

        try
        {
            return XmlConvert.ToDouble(text.Trim());
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new FormatException($"{what} holds \"{text}\", which is not a number");
        }
    }

    private static bool ParseBool(string? text, bool fallback, string what)
    {
        if (text is null)
        {
            return fallback;
        }

        if (text.Trim().Length == 0)
        {
            throw new FormatException($"{what} is there but empty, and an empty value is not the same as a missing one");
        }

        var trimmed = text.Trim();
        if (trimmed == "1")
        {
            return true;
        }

        if (trimmed == "0")
        {
            return false;
        }

        return bool.TryParse(trimmed, out var value)
            ? value
            : throw new FormatException($"{what} holds \"{text}\", which is neither true nor false");
    }

    private static string Text(int value) => XmlConvert.ToString(value);

    private static string Text(double value) => XmlConvert.ToString(value);

    private static string Text(bool value) => XmlConvert.ToString(value);

    private static string Text(DateTime value) => XmlConvert.ToString(value, XmlDateTimeSerializationMode.RoundtripKind);
}
