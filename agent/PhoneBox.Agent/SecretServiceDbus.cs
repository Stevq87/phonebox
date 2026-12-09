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
    private const string DefaultCollection = "/org/freedesktop/secrets/aliases/default";
    private const string ServiceIface = "org.freedesktop.Secret.Service";
    private const string CollectionIface = "org.freedesktop.Secret.Collection";
    private const string ItemIface = "org.freedesktop.Secret.Item";
    private const string Application = "phonebox";

    private static readonly object Gate = new();
    private static bool _probed, _available;
    private static string _unavailable = "No Secret Service on the session bus (GNOME Keyring or KWallet).";

    public bool Available { get { Ensure(); return _available; } }
    public string UnavailableMessage { get { Ensure(); return _unavailable; } }

    public string? Get(string name)
    {
        if (!Available) return null;
        try { return WithSession((conn, session) => Lookup(conn, session, name)); }
        catch { return null; }
    }

    public string? Set(string name, string? value)
    {
        if (!Available) return UnavailableMessage;
        try
        {
            WithSession((conn, session) =>
            {
                if (string.IsNullOrEmpty(value)) Delete(conn, name);
                else Put(conn, session, name, value);
                return 0;
            });
            return null;
        }
        catch (Exception ex) { return UnavailableMessage + " (" + ex.Message + ")"; }
    }

    private void Ensure()
    {
        lock (Gate)
        {
            if (_probed) return;
            _probed = true;
            try
            {
                if (string.IsNullOrEmpty(DBusAddress.Session))
                {
                    _unavailable = "No D-Bus session bus. PhoneBox will not store API keys in config.json.";
                    return;
                }
                WithSession((_, _) => 0);
                _available = true;
                _unavailable = "";
            }
            catch (Exception ex)
            {
                _available = false;
                _unavailable = "Secret Service is not available on the session bus (start GNOME Keyring or KWallet). PhoneBox will not store API keys in config.json. (" + ex.Message + ")";
            }
        }
    }

    private static T WithSession<T>(Func<DBusConnection, string, T> work)
    {
        var address = DBusAddress.Session ?? throw new InvalidOperationException("no session bus");
        using var conn = new DBusConnection(address);
        if (!conn.ConnectAsync().AsTask().Wait(TimeSpan.FromSeconds(3)))
            throw new TimeoutException("D-Bus session connect timed out");
        var session = OpenSession(conn);
        try { return work(conn, session); }
        finally
        {
            try { Call(conn, session, "org.freedesktop.Secret.Session", "Close", "", (_, _) => 0); } catch { }
        }
    }

    private static string OpenSession(DBusConnection conn)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(Destination, ServicePath, ServiceIface, "OpenSession", "sv", default);
        w.WriteString("plain");
        w.WriteVariantString("");
        return Call(conn, w.CreateMessage(), (m, _) =>
        {
            var r = m.GetBodyReader();
            r.ReadVariantValue();
            return r.ReadObjectPathAsString();
        });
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
            Call(conn, item, ItemIface, "Delete", "", (_, _) => 0);
    }

    private static void Put(DBusConnection conn, string session, string name, string value)
    {
        var w = conn.GetMessageWriter();
        try
        {
            w.WriteMethodCallHeader(Destination, DefaultCollection, CollectionIface, "CreateItem", "a{sv}(oayays)b", default);

            var props = w.WriteDictionaryStart();
            w.WriteDictionaryEntryStart();
            w.WriteString("org.freedesktop.Secret.Item.Label");
            w.WriteVariantString("PhoneBox " + name);
            w.WriteDictionaryEntryStart();
            w.WriteString("org.freedesktop.Secret.Item.Attributes");
            w.WriteVariantSignature("a{ss}");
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
                r.ReadObjectPathAsString();
                r.ReadObjectPathAsString();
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
            using var u = conn.GetMessageWriter();
            u.WriteMethodCallHeader(Destination, ServicePath, ServiceIface, "Unlock", "ao", default);
            u.WriteArray(locked.Select(p => new ObjectPath(p)).ToArray());
            var newly = Call(conn, u.CreateMessage(), (m, _) =>
            {
                var r = m.GetBodyReader();
                var paths = r.ReadArrayOfObjectPath().Select(p => p.ToString()).ToList();
                r.ReadObjectPathAsString();
                return paths;
            });
            unlocked.AddRange(newly);
        }
        return unlocked;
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
        if (!task.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Secret Service timed out");
        return task.Result;
    }
}
