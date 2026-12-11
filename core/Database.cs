using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiniNinjas.Data;

/// <summary>
/// A small database in plain C#: tables of rows, each row a C# record with a key, kept in one file.
/// The launcher's skins live in one, the account server's players in another.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ WRITTEN HERE RATHER THAN TAKEN FROM A PACKAGE (SQLite and friends): those bring a native .dll,
/// and one more unsigned .dll is one more thing for Windows to block on a player's PC.
/// </para>
/// <para>
/// How it keeps its word: the file is a journal. Every change is ONE line added at the end, flushed
/// to the disk before <see cref="Commit"/> returns; opening it replays the lines. A power cut can only
/// tear the last line, and a torn line is dropped whole, so a change is either all there or not there.
/// When most lines are out of date the file is rewritten (to a new file that then takes its place,
/// the old one kept as .bak).
/// </para>
/// <para>
/// ⚠ ROWS ARE RECORDS AND ARE NEVER CHANGED IN PLACE: read one, make a new one (<c>with</c>), Put it.
/// </para>
/// </remarks>
public sealed class Database : IDisposable
{
    internal readonly object Gate = new();
    readonly string _path;
    readonly bool _shared;
    readonly Dictionary<string, ITable> _tables = [];
    readonly Dictionary<string, Dictionary<string, JsonElement>> _unclaimed = [];   // rows of tables nobody has asked for yet
    FileStream? _file;          // held open when we are the only ones using it
    long _read;                 // how much of the file is in memory
    string _generation = "";
    int _lines;
    DateTime _looked;
    List<Op>? _batch;

    internal static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal sealed record Op(string T, string K, JsonElement? V);

    Database(string path, bool shared) { _path = path; _shared = shared; }

    /// <summary>
    /// Open (or start) the database in <paramref name="path"/>. <paramref name="shared"/>: other
    /// programs may have it open too (two launchers), so the file is only touched for the moment
    /// each change takes, and their changes are picked up.
    /// </summary>
    public static Database Open(string path, bool shared = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var db = new Database(path, shared);
        lock (db.Gate)
        {
            if (!shared)
            {
                try { db._file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); }
                catch (IOException e) { throw new IOException($"{Path.GetFileName(path)} is being used by another program ({e.Message})"); }
            }
            using (db.Hold(out var f)) db.CatchUp(f);
            db.CompactIfWorthIt();
        }
        return db;
    }

    /// <summary>A table of <typeparamref name="T"/>; <paramref name="key"/> says what a row is called.</summary>
    public Table<T> Table<T>(string name, Func<T, string> key) where T : class
    {
        lock (Gate)
        {
            if (_tables.TryGetValue(name, out var have)) return (Table<T>)have;
            var t = new Table<T>(this, name, key);
            _tables[name] = t;
            if (_unclaimed.Remove(name, out var rows)) foreach (var (k, v) in rows) ((ITable)t).Load(k, v);
            return t;
        }
    }

    /// <summary>Make several changes as one: all of them are kept, or none.</summary>
    public void Together(Action changes)
    {
        lock (Gate)
        {
            if (_batch is not null) { changes(); return; }
            _batch = [];
            try { changes(); }
            catch
            {
                // none of it: back to what the file says
                _batch = null;
                Forget(); _read = 0;
                using (Hold(out var f)) CatchUp(f);
                throw;
            }
            var ops = _batch; _batch = null;
            if (ops.Count > 0) Commit(ops);
        }
    }

    internal void Write(Op op)
    {
        if (_batch is not null) _batch.Add(op); else Commit([op]);
    }

    /// <summary>Pick up what another program wrote (shared databases; looked for at most twice a second).</summary>
    internal void Fresh()
    {
        if (!_shared || _batch is not null || (DateTime.UtcNow - _looked).TotalMilliseconds < 500) return;
        _looked = DateTime.UtcNow;
        try { if (new FileInfo(_path) is { Exists: true } fi && fi.Length != _read) using (Hold(out var f)) CatchUp(f); }
        catch (IOException) { }
    }

    // ── the file ────────────────────────────────────────────────────────────────────────────

    /// <summary>The file, for as long as the result is held; waits its turn on a shared one.</summary>
    IDisposable? Hold(out FileStream f)
    {
        if (_file is not null) { f = _file; return null; }
        for (int tries = 0; ; tries++)
            try { f = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); return f; }
            catch (IOException) when (tries < 60) { Thread.Sleep(50); }
    }

    void Commit(List<Op> ops)
    {
        using (Hold(out var f))
        {
            CatchUp(f);
            f.Seek(0, SeekOrigin.End);
            var line = JsonSerializer.SerializeToUtf8Bytes(ops, Json);
            var buf = new byte[line.Length + 1];
            line.CopyTo(buf, 0); buf[^1] = (byte)'\n';
            f.Write(buf);
            f.Flush(flushToDisk: true);
            _read = f.Length; _lines++;
        }
    }

    /// <summary>Read what the file has that memory has not; start over if it is not the file we knew.</summary>
    void CatchUp(FileStream f)
    {
        if (f.Length == 0)
        {
            _generation = Guid.NewGuid().ToString("N");
            f.Write(Encoding.UTF8.GetBytes($"{{\"minininjas\":1,\"generation\":\"{_generation}\"}}\n"));
            f.Flush(true);
            _read = f.Length;
            return;
        }
        if (_read > 0 && (f.Length < _read || Generation(f) != _generation)) { Forget(); _read = 0; }
        if (_read == 0) _generation = Generation(f);
        if (f.Length == _read) return;

        f.Seek(_read, SeekOrigin.Begin);
        var bytes = new byte[f.Length - _read];
        f.ReadExactly(bytes);
        int start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != '\n') continue;
            Replay(bytes.AsSpan(start, i - start));
            start = i + 1;
        }
        _read += start;
        // half a line at the end: a write the power went out on. It never happened.
        if (start < bytes.Length) { f.SetLength(_read); f.Flush(true); }
    }

    static string Generation(FileStream f)
    {
        f.Seek(0, SeekOrigin.Begin);
        var head = new byte[200];
        int n = f.Read(head, 0, head.Length), end = Array.IndexOf(head, (byte)'\n', 0, n);
        try { return end > 0 ? JsonDocument.Parse(head.AsMemory(0, end)).RootElement.GetProperty("generation").GetString() ?? "" : ""; }
        catch { return ""; }
    }

    void Replay(ReadOnlySpan<byte> line)
    {
        if (line.Length == 0 || line[0] != (byte)'[') return;       // the heading
        List<Op>? ops;
        try { ops = JsonSerializer.Deserialize<List<Op>>(line, Json); } catch (JsonException) { return; }
        _lines++;
        foreach (var op in ops ?? [])
            if (_tables.TryGetValue(op.T, out var t)) { if (op.V is { } v) t.Load(op.K, v); else t.Drop(op.K); }
            else
            {
                if (!_unclaimed.TryGetValue(op.T, out var rows)) _unclaimed[op.T] = rows = [];
                if (op.V is { } v) rows[op.K] = v; else rows.Remove(op.K);
            }
    }

    void Forget() { foreach (var t in _tables.Values) t.Clear(); _unclaimed.Clear(); _lines = 0; }

    void CompactIfWorthIt()
    {
        int rows = _unclaimed.Values.Sum(r => r.Count) + _tables.Values.Sum(t => t.Count);
        if (_lines < 500 || _lines < rows * 3) return;
        var tmp = _path + ".new";
        try
        {
            _generation = Guid.NewGuid().ToString("N");
            using (var o = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            {
                o.Write(Encoding.UTF8.GetBytes($"{{\"minininjas\":1,\"generation\":\"{_generation}\"}}\n"));
                foreach (var (name, table) in _unclaimed)
                    foreach (var (k, v) in table)
                    {
                        o.Write(JsonSerializer.SerializeToUtf8Bytes(new List<Op> { new(name, k, v) }, Json));
                        o.WriteByte((byte)'\n');
                    }
                o.Flush(true);
            }
            _file?.Dispose(); _file = null;
            File.Replace(tmp, _path, _path + ".bak");
            if (!_shared) _file = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            _read = new FileInfo(_path).Length; _lines = rows;
        }
        catch (IOException)
        {
            // someone else has it: another time
            try { File.Delete(tmp); } catch { }
            if (!_shared && _file is null) _file = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            Forget(); _read = 0;
            using (Hold(out var f)) CatchUp(f);
        }
    }

    public void Dispose() { lock (Gate) { _file?.Dispose(); _file = null; } }

    internal interface ITable { int Count { get; } void Load(string key, JsonElement v); void Drop(string key); void Clear(); }
}

/// <summary>A table's rows. Reading gives the rows themselves (records, never changed in place).</summary>
public sealed class Table<T> : Database.ITable where T : class
{
    readonly Database _db;
    readonly string _name;
    readonly Func<T, string> _key;
    readonly Dictionary<string, T> _rows = new(StringComparer.Ordinal);

    internal Table(Database db, string name, Func<T, string> key) { _db = db; _name = name; _key = key; }

    public T? Get(string key) { lock (_db.Gate) { _db.Fresh(); return _rows.GetValueOrDefault(key); } }
    public List<T> All() { lock (_db.Gate) { _db.Fresh(); return [.. _rows.Values]; } }
    public List<T> Where(Func<T, bool> want) { lock (_db.Gate) { _db.Fresh(); return [.. _rows.Values.Where(want)]; } }
    public T? First(Func<T, bool> want) { lock (_db.Gate) { _db.Fresh(); return _rows.Values.FirstOrDefault(want); } }

    public void Put(T row)
    {
        lock (_db.Gate)
        {
            var k = _key(row);
            _db.Write(new(_name, k, JsonSerializer.SerializeToElement(row, Database.Json)));
            _rows[k] = row;
        }
    }

    /// <summary>Add a row only if its key is free; false if someone has it.</summary>
    public bool Add(T row) { lock (_db.Gate) { _db.Fresh(); if (_rows.ContainsKey(_key(row))) return false; Put(row); return true; } }

    /// <summary>Change a row: the new row <paramref name="change"/> makes of the old one is kept. Null if there is none.</summary>
    public T? Change(string key, Func<T, T> change)
    {
        lock (_db.Gate)
        {
            _db.Fresh();
            if (!_rows.TryGetValue(key, out var old)) return null;
            var now = change(old);
            if (!Equals(now, old)) Put(now);
            return now;
        }
    }

    public bool Remove(string key)
    {
        lock (_db.Gate)
        {
            if (!_rows.ContainsKey(key)) return false;
            _db.Write(new(_name, key, null));
            return _rows.Remove(key);
        }
    }

    int Database.ITable.Count => _rows.Count;
    void Database.ITable.Load(string key, JsonElement v) { try { if (v.Deserialize<T>(Database.Json) is { } r) _rows[key] = r; } catch (JsonException) { } }
    void Database.ITable.Drop(string key) => _rows.Remove(key);
    void Database.ITable.Clear() => _rows.Clear();
}
