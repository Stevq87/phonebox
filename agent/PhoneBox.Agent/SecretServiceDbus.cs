using System.Text;
using Tmds.DBus.Protocol;

namespace PhoneBox.Agent;

/// <summary>
/// Linux Secret Service over the session bus (<c>org.freedesktop.secrets</c>).
/// Works with GNOME Keyring / KWallet even when the <c>secret-tool</c> CLI is not installed.
/// </summary>
internal sealed class DbusSecretServiceStore : ISecretStore
{
    private const string Destination = "org.freedesktop.secrets";
    private const string ServicePath = "/org/freedesktop/secrets";
    private const string AliasCollection = "/org/freedesktop/secrets/aliases/default";
    private const string ServiceIface = "org.freedesktop.Secret.Service";
    private const string CollectionIface = "org.freedesktop.Secret.Collection";
    private const string ItemIface = "org.freedesktop.Secret.Item";
    private const string Application = "phonebox";
    private const string PromptNone = "/";

    private static readonly object Gate = new();
    private static bool _available;
    private static DateTime _nextProbe;
    private static string _unavailable = "No Secret Service on the session bus (GNOME Keyring or KWallet).";

    /// <summary>Tests replace this to capture warnings without secret values.</summary>
    internal static Action<string> Warn = static msg => Console.Error.WriteLine("warning: " + msg);

    public bool Available { get { Probe(allowCache: true); return _available; } }
    public string UnavailableMessage { get { Probe(allowCache: true); return _unavailable; } }

    /// <summary>Re-check now. Used while waiting for the login keyring at startup.</summary>
    internal bool ProbeNow() { Probe(allowCache: false); return _available; }

    internal static void ResetProbeForTests()
    {
        lock (Gate)
        {
            _available = false;
            _nextProbe = DateTime.MinValue;
            _unavailable = "No Secret Service on the session bus (GNOME Keyring or KWallet).";
        }
    }

    public string? Get(string name)
    {
        if (!Available) return null;
        try { return WithSession((conn, session, _) => Lookup(conn, session, name)); }
        catch (Exception ex)
        {
            Warn("Secret Service Get failed: " + Describe(ex));
            return null;
        }
    }

    public string? Set(string name, string? value)
    {
        if (!Available) return UnavailableMessage;
        try
        {
            WithSession((conn, session, collection) =>
            {
                if (string.IsNullOrEmpty(value)) Delete(conn, name);
                else Put(conn, session, collection, name, value);
                return 0;
            });
            return null;
        }
        catch (Exception ex)
        {
            var reason = Describe(ex);
            Warn("Secret Service Set failed: " + reason);
            return UnavailableMessage + " (" + reason + ")";
        }
    }

    private void Probe(bool allowCache)
    {
        lock (Gate)
        {
            if (_available) return;
            if (allowCache && _nextProbe > DateTime.UtcNow) return;
            try
            {
                var address = ResolveSessionBusAddress();
                if (string.IsNullOrEmpty(address))
                {
                    _unavailable = "No D-Bus session bus (DBUS_SESSION_BUS_ADDRESS / XDG_RUNTIME_DIR/bus). PhoneBox will not store API keys in config.json.";
                    _nextProbe = DateTime.UtcNow.AddSeconds(2);
                    Warn(_unavailable);
                    return;
                }
                WithSession((_, _, _) => 0);
                _available = true;
                _unavailable = "";
            }
            catch (Exception ex)
            {
                _available = false;
                _unavailable = "Secret Service is not ready on the session bus (GNOME Keyring or KWallet). " + Describe(ex);
                _nextProbe = DateTime.UtcNow.AddSeconds(2);
                Warn(_unavailable);
            }
        }
    }

    /// <summary>
    /// Tmds.DBus.Protocol.DBusAddress.Session skips XDG_RUNTIME_DIR/bus and falls back to X11,
    /// which a systemd user service usually does not have. Prefer the env var, then the runtime socket.
    /// </summary>
    internal static string? ResolveSessionBusAddress(
        string? dbusSessionBusAddress = null,
        string? xdgRuntimeDir = null,
        Func<string, bool>? fileExists = null)
    {
        var fromEnv = dbusSessionBusAddress ?? Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv.Trim();

        var runtime = xdgRuntimeDir ?? Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtime))
        {
            var socket = Path.Combine(runtime, "bus");
            if ((fileExists ?? File.Exists)(socket)) return "unix:path=" + socket;
        }

        return DBusAddress.Session;
    }

    private static T WithSession<T>(Func<DBusConnection, string, string, T> work)
    {
        var address = ResolveSessionBusAddress() ?? throw new InvalidOperationException("no session bus");
        using var conn = new DBusConnection(address);
        if (!conn.ConnectAsync().AsTask().Wait(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("D-Bus session connect timed out");
        var session = OpenSession(conn);
        try
        {
            var collection = ReadDefaultCollection(conn);
            return work(conn, session, collection);
        }
        finally
        {
            try { Call(conn, session, "org.freedesktop.Secret.Session", "Close", "", (_, _) => 0); } catch { }
        }
    }

    private static string OpenSession(DBusConnection conn)
    {
        try { return OpenSessionCore(conn, "plain", writePlain: true); }
        catch (Exception ex) when (IsNotSupported(ex))
        {
            throw new InvalidOperationException(
                "Secret Service rejected the 'plain' session algorithm. Encrypted DH sessions are not used on the local unix socket. " + Describe(ex), ex);
        }
    }

    private static string OpenSessionCore(DBusConnection conn, string algorithm, bool writePlain)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(Destination, ServicePath, ServiceIface, "OpenSession", "sv", default);
        w.WriteString(algorithm);
        if (writePlain) w.WriteVariantString("");
        return Call(conn, w.CreateMessage(), (m, _) =>
        {
            var r = m.GetBodyReader();
            r.ReadVariantValue();
            return r.ReadObjectPathAsString();
        });
    }

    private static string ReadDefaultCollection(DBusConnection conn)
    {
        try
        {
            using var w = conn.GetMessageWriter();
            w.WriteMethodCallHeader(Destination, ServicePath, ServiceIface, "ReadAlias", "s", default);
            w.WriteString("default");
            var path = Call(conn, w.CreateMessage(), (m, _) => m.GetBodyReader().ReadObjectPathAsString());
            if (!string.IsNullOrEmpty(path) && path != PromptNone) return path;
        }
        catch (Exception ex)
        {
            Warn("ReadAlias('default') failed, using " + AliasCollection + ": " + Describe(ex));
        }
        return AliasCollection;
    }

    private static string? Lookup(DBusConnection conn, string session, string name)
    {
        var items = Find(conn, name, unlock: true);
        if (items.Count == 0) return null;
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(Destination, ServicePath, ServiceIface, "GetSecrets", "aoo", default);
        w.WriteArray(items.Select(p => new ObjectPath(p)).ToArray());
        w.WriteObjectPath(session);
        return Call(conn, w.CreateMessage(), (m, _) =>
        {
            var r = m.GetBodyReader();
            var end = r.ReadDictionaryStart();
            while (r.HasNext(end))
            {
                r.ReadObjectPathAsString();
                r.AlignStruct();
                r.ReadObjectPathAsString();
                r.ReadArrayOfByte();
                var bytes = r.ReadArrayOfByte();
                r.ReadString();
                return Encoding.UTF8.GetString(bytes);
            }
            return null;
        });
    }

    private static void Delete(DBusConnection conn, string name)
    {
        foreach (var item in Find(conn, name, unlock: true))
            Call(conn, item, ItemIface, "Delete", "", (m, _) =>
            {
                var prompt = m.GetBodyReader().ReadObjectPathAsString();
                RejectPrompt(prompt, "Delete");
                return 0;
            });
    }

    private static void Put(DBusConnection conn, string session, string collection, string name, string value)
    {
        UnlockPath(conn, collection);
        var w = conn.GetMessageWriter();
        try
        {
            w.WriteMethodCallHeader(Destination, collection, CollectionIface, "CreateItem", "a{sv}(oayays)b", default);

            var props = w.WriteDictionaryStart();
            w.WriteDictionaryEntryStart();
            w.WriteString("org.freedesktop.Secret.Item.Label");
            w.WriteVariantString("PhoneBox " + name);
            w.WriteDictionaryEntryStart();
            w.WriteString("org.freedesktop.Secret.Item.Attributes");
            // Variant discriminator for a{ss}, then the dict. WriteVariantSignature would wrap a signature (`g`), which gnome-keyring rejects.
            w.WriteSignature("a{ss}");
            WriteAttrs(ref w, name);
            w.WriteDictionaryEnd(props);

            w.WriteStructureStart();
            w.WriteObjectPath(session);
            w.WriteArray(Array.Empty<byte>());
            w.WriteArray(Encoding.UTF8.GetBytes(value));
            w.WriteString("text/plain");
            w.WriteBool(true);

            Call(conn, w.CreateMessage(), (m, _) =>
            {
                var r = m.GetBodyReader();
                var item = r.ReadObjectPathAsString();
                var prompt = r.ReadObjectPathAsString();
                if (string.IsNullOrEmpty(item) || item == PromptNone)
                    RejectPrompt(prompt, "CreateItem");
                return 0;
            });
        }
        finally { w.Dispose(); }
    }

    private static List<string> Find(DBusConnection conn, string name, bool unlock)
    {
        List<string> unlocked;
        List<string> locked;
        var w = conn.GetMessageWriter();
        try
        {
            w.WriteMethodCallHeader(Destination, ServicePath, ServiceIface, "SearchItems", "a{ss}", default);
            WriteAttrs(ref w, name);
            (unlocked, locked) = Call(conn, w.CreateMessage(), (m, _) =>
            {
                var r = m.GetBodyReader();
                return (r.ReadArrayOfObjectPath().Select(p => p.ToString()).ToList(),
                        r.ReadArrayOfObjectPath().Select(p => p.ToString()).ToList());
            });
        }
        finally { w.Dispose(); }
        if (unlock && locked.Count > 0)
        {
            foreach (var path in locked)
                UnlockPath(conn, path);
            unlocked.AddRange(locked);
        }
        return unlocked;
    }

    private static void UnlockPath(DBusConnection conn, string path)
    {
        using var u = conn.GetMessageWriter();
        u.WriteMethodCallHeader(Destination, ServicePath, ServiceIface, "Unlock", "ao", default);
        u.WriteArray(new[] { new ObjectPath(path) });
        Call(conn, u.CreateMessage(), (m, _) =>
        {
            var r = m.GetBodyReader();
            r.ReadArrayOfObjectPath();
            var prompt = r.ReadObjectPathAsString();
            RejectPrompt(prompt, "Unlock");
            return 0;
        });
    }

    private static void RejectPrompt(string? prompt, string op)
    {
        if (!string.IsNullOrEmpty(prompt) && prompt != PromptNone)
            throw new InvalidOperationException(op + " needs a Secret Service prompt (login keyring locked). Will retry.");
    }

    private static void WriteAttrs(ref MessageWriter w, string name)
    {
        var start = w.WriteDictionaryStart();
        w.WriteDictionaryEntryStart();
        w.WriteString("application");
        w.WriteString(Application);
        w.WriteDictionaryEntryStart();
        w.WriteString("name");
        w.WriteString(name);
        w.WriteDictionaryEnd(start);
    }

    private static T Call<T>(DBusConnection conn, string path, string iface, string member, string signature, MessageValueReader<T> reader)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(Destination, path, iface, member, signature, default);
        return Call(conn, w.CreateMessage(), reader);
    }

    private static T Call<T>(DBusConnection conn, MessageBuffer message, MessageValueReader<T> reader)
    {
        var task = conn.CallMethodAsync(message, reader, null);
        if (!task.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("Secret Service timed out");
        return task.Result;
    }

    private static bool IsNotSupported(Exception ex) =>
        ex.Message.Contains("NotSupported", StringComparison.OrdinalIgnoreCase)
        || ex.ToString().Contains("NotSupported", StringComparison.OrdinalIgnoreCase);

    private static string Describe(Exception ex)
    {
        var msg = ex.InnerException?.Message ?? ex.Message;
        msg = msg.ReplaceLineEndings(" ").Trim();
        if (msg.Length > 240) msg = msg[..240];
        return msg;
    }
}
