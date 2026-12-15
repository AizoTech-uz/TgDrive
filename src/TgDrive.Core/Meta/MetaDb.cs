using Microsoft.Data.Sqlite;

namespace TgDrive.Core.Meta;

public enum FsError { NotFound, Exists, NotEmpty, NotADirectory, IsADirectory, InvalidName }

public sealed class FsException(FsError error, string? message = null) : IOException(message ?? error.ToString())
{
    public FsError Error { get; } = error;
}

public static class NodeState
{
    public const int Synced = 0;
    public const int Dirty = 1;
}

public sealed record NodeRow(long Id, long Parent, string Name, bool IsDir, long Size, uint Attrs,
    long CTime, long MTime, long ATime, int State, long Version);

public sealed record ExtentRow(long Object, long ObjOffset, long Length);

public sealed record ObjectRow(long Id, int Kind, byte[] Salt, long PlainSize, string? Location);

public sealed class MetaDb : IDisposable
{
    public const long RootId = 1;
    private const int SchemaVersion = 1;

    private readonly SqliteConnection _c;
    private readonly object _lock = new();
    private long _changeGen;

    public string Path { get; }

    public long ChangeGeneration => Interlocked.Read(ref _changeGen);

    public MetaDb(string path)
    {
        Path = path;
        _c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _c.Open();
        Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=OFF;");
        Exec("""
            CREATE TABLE IF NOT EXISTS nodes(
              id INTEGER PRIMARY KEY, parent INTEGER NOT NULL, name TEXT NOT NULL, name_key TEXT NOT NULL,
              is_dir INTEGER NOT NULL, size INTEGER NOT NULL DEFAULT 0, attrs INTEGER NOT NULL DEFAULT 0,
              ctime INTEGER NOT NULL, mtime INTEGER NOT NULL, atime INTEGER NOT NULL,
              state INTEGER NOT NULL DEFAULT 0, version INTEGER NOT NULL DEFAULT 0);
            CREATE UNIQUE INDEX IF NOT EXISTS nodes_parent_name ON nodes(parent, name_key);
            CREATE TABLE IF NOT EXISTS objects(
              id INTEGER PRIMARY KEY, kind INTEGER NOT NULL, salt BLOB NOT NULL, plain_size INTEGER NOT NULL,
              loc TEXT, created INTEGER NOT NULL, dead_since INTEGER);
            CREATE TABLE IF NOT EXISTS extents(
              node INTEGER NOT NULL, seq INTEGER NOT NULL, object INTEGER NOT NULL,
              obj_offset INTEGER NOT NULL, length INTEGER NOT NULL, PRIMARY KEY(node, seq));
            CREATE INDEX IF NOT EXISTS extents_object ON extents(object);
            CREATE TABLE IF NOT EXISTS kv(k TEXT PRIMARY KEY, v TEXT);
            """);
        lock (_lock)
        {
            if (Scalar<long>("SELECT count(*) FROM nodes WHERE id=1") == 0)
            {
                long now = Now();
                Exec("INSERT INTO nodes(id,parent,name,name_key,is_dir,attrs,ctime,mtime,atime) VALUES(1,0,'','',1,16,$t,$t,$t)",
                    ("$t", now));
                Exec("INSERT OR REPLACE INTO kv(k,v) VALUES('schema',$v)", ("$v", SchemaVersion.ToString()));
            }
        }
    }

    public static long Now() => DateTime.UtcNow.ToFileTimeUtc();

    public static string NameKey(string name) => name.ToUpperInvariant();

    public static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255 || name is "." or ".." ||
            name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|', '\0']) >= 0)
            throw new FsException(FsError.InvalidName, "invalid name: " + name);
    }

    public NodeRow? Get(long id)
    {
        lock (_lock) return ReadNodes("SELECT * FROM nodes WHERE id=$id", ("$id", id)).FirstOrDefault();
    }

    public NodeRow? Lookup(long parent, string name)
    {
        lock (_lock)
            return ReadNodes("SELECT * FROM nodes WHERE parent=$p AND name_key=$k", ("$p", parent), ("$k", NameKey(name)))
                .FirstOrDefault();
    }

    public NodeRow? Resolve(string path)
    {
        var node = Get(RootId);
        foreach (var part in path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (node is null || !node.IsDir) return null;
            node = Lookup(node.Id, part);
        }
        return node;
    }

    public List<NodeRow> Children(long parent, string? afterKey = null, int limit = int.MaxValue)
    {
        lock (_lock)
            return ReadNodes(
                "SELECT * FROM nodes WHERE parent=$p AND id<>1 AND ($a IS NULL OR name_key>$a) ORDER BY name_key LIMIT $l",
                ("$p", parent), ("$a", (object?)afterKey ?? DBNull.Value), ("$l", limit));
    }

    public bool HasChildren(long id)
    {
        lock (_lock) return Scalar<long>("SELECT count(*) FROM (SELECT 1 FROM nodes WHERE parent=$p AND id<>1 LIMIT 1)", ("$p", id)) > 0;
    }

    public NodeRow Create(long parent, string name, bool isDir, uint attrs)
    {
        ValidateName(name);
        lock (_lock)
        {
            var p = ReadNodes("SELECT * FROM nodes WHERE id=$id", ("$id", parent)).FirstOrDefault()
                    ?? throw new FsException(FsError.NotFound, "parent not found");
            if (!p.IsDir) throw new FsException(FsError.NotADirectory);
            if (Scalar<long>("SELECT count(*) FROM nodes WHERE parent=$p AND name_key=$k", ("$p", parent), ("$k", NameKey(name))) > 0)
                throw new FsException(FsError.Exists, "already exists: " + name);
            long now = Now();
            long id = Scalar<long>("""
                INSERT INTO nodes(parent,name,name_key,is_dir,attrs,ctime,mtime,atime)
                VALUES($p,$n,$k,$d,$a,$t,$t,$t) RETURNING id
                """, ("$p", parent), ("$n", name), ("$k", NameKey(name)), ("$d", isDir ? 1 : 0), ("$a", (long)attrs), ("$t", now));
            Touch(parent, now);
            Changed();
            return ReadNodes("SELECT * FROM nodes WHERE id=$id", ("$id", id)).First();
        }
    }

    public long UpdateFile(long id, long size, long mtime, int state, bool bumpVersion)
    {
        lock (_lock)
        {
            Exec("UPDATE nodes SET size=$s, mtime=$m, state=$st, version=version+$b WHERE id=$id",
                ("$s", size), ("$m", mtime), ("$st", state), ("$b", bumpVersion ? 1 : 0), ("$id", id));
            Changed();
            return Scalar<long>("SELECT version FROM nodes WHERE id=$id", ("$id", id));
        }
    }

    public void SetInfo(long id, uint? attrs, long? ctime, long? mtime, long? atime)
    {
        lock (_lock)
        {
            Exec("""
                UPDATE nodes SET attrs=coalesce($a,attrs), ctime=coalesce($c,ctime),
                  mtime=coalesce($m,mtime), atime=coalesce($at,atime) WHERE id=$id
                """,
                ("$a", attrs.HasValue ? (long)attrs.Value : DBNull.Value), ("$c", (object?)ctime ?? DBNull.Value),
                ("$m", (object?)mtime ?? DBNull.Value), ("$at", (object?)atime ?? DBNull.Value), ("$id", id));
            Changed();
        }
    }

    public long? Move(long id, long newParent, string newName, bool replace)
    {
        ValidateName(newName);
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            var node = ReadNodes("SELECT * FROM nodes WHERE id=$id", ("$id", id)).FirstOrDefault()
                       ?? throw new FsException(FsError.NotFound);
            var parent = ReadNodes("SELECT * FROM nodes WHERE id=$id", ("$id", newParent)).FirstOrDefault()
                         ?? throw new FsException(FsError.NotFound, "target directory not found");
            if (!parent.IsDir) throw new FsException(FsError.NotADirectory);
            if (node.IsDir)
            {
                for (long p = newParent; p != 0; p = Scalar<long>("SELECT parent FROM nodes WHERE id=$id", ("$id", p)))
                    if (p == id) throw new FsException(FsError.InvalidName, "cannot move a directory into itself");
            }
            long? replaced = null;
            var existing = ReadNodes("SELECT * FROM nodes WHERE parent=$p AND name_key=$k", ("$p", newParent), ("$k", NameKey(newName)))
                .FirstOrDefault();
            if (existing is not null && existing.Id != id)
            {
                if (!replace) throw new FsException(FsError.Exists);
                if (existing.IsDir) throw new FsException(FsError.IsADirectory, "cannot replace a directory");
                Exec("DELETE FROM extents WHERE node=$id", ("$id", existing.Id));
                Exec("DELETE FROM nodes WHERE id=$id", ("$id", existing.Id));
                replaced = existing.Id;
            }
            long now = Now();
            Exec("UPDATE nodes SET parent=$p, name=$n, name_key=$k WHERE id=$id",
                ("$p", newParent), ("$n", newName), ("$k", NameKey(newName)), ("$id", id));
            Touch(node.Parent, now);
            if (newParent != node.Parent) Touch(newParent, now);
            tx.Commit();
            Changed();
            return replaced;
        }
    }

    public void Delete(long id)
    {
        if (id == RootId) throw new FsException(FsError.InvalidName, "cannot delete the root");
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            var node = ReadNodes("SELECT * FROM nodes WHERE id=$id", ("$id", id)).FirstOrDefault()
                       ?? throw new FsException(FsError.NotFound);
            if (node.IsDir && Scalar<long>("SELECT count(*) FROM nodes WHERE parent=$id", ("$id", id)) > 0)
                throw new FsException(FsError.NotEmpty);
            Exec("DELETE FROM extents WHERE node=$id", ("$id", id));
            Exec("DELETE FROM nodes WHERE id=$id", ("$id", id));
            Touch(node.Parent, Now());
            tx.Commit();
            Changed();
        }
    }

    public List<(long Id, long Size, long Version)> DirtyNodes()
    {
        lock (_lock)
        {
            var list = new List<(long, long, long)>();
            using var cmd = Cmd("SELECT id,size,version FROM nodes WHERE state=1 ORDER BY id");
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
            return list;
        }
    }

    public void RevertDirty(long id)
    {
        lock (_lock)
        {
            Exec("UPDATE nodes SET state=0, size=(SELECT coalesce(sum(length),0) FROM extents WHERE node=$id) WHERE id=$id",
                ("$id", id));
            Changed();
        }
    }

    public int RevertAllDirty()
    {
        lock (_lock)
        {
            int n = Exec("""
                UPDATE nodes SET state=0, size=(SELECT coalesce(sum(length),0) FROM extents WHERE extents.node=nodes.id)
                WHERE state=1
                """);
            Changed();
            return n;
        }
    }

    public (long Files, long Dirs, long Bytes) Totals()
    {
        lock (_lock)
        {
            using var cmd = Cmd("SELECT sum(is_dir=0), sum(is_dir=1)-1, coalesce(sum(CASE WHEN is_dir=0 THEN size END),0) FROM nodes");
            using var r = cmd.ExecuteReader();
            r.Read();
            return (r.IsDBNull(0) ? 0 : r.GetInt64(0), r.IsDBNull(1) ? 0 : r.GetInt64(1), r.GetInt64(2));
        }
    }

    public List<ExtentRow> Extents(long node)
    {
        lock (_lock)
        {
            var list = new List<ExtentRow>();
            using var cmd = Cmd("SELECT object,obj_offset,length FROM extents WHERE node=$n ORDER BY seq", ("$n", node));
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new ExtentRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
            return list;
        }
    }

    public long InsertObject(int kind, byte[] salt, long plainSize)
    {
        lock (_lock)
            return Scalar<long>("INSERT INTO objects(kind,salt,plain_size,created) VALUES($k,$s,$p,$t) RETURNING id",
                ("$k", kind), ("$s", salt), ("$p", plainSize), ("$t", Now()));
    }

    public void SetObjectLocation(long id, string location)
    {
        lock (_lock) Exec("UPDATE objects SET loc=$l WHERE id=$id", ("$l", location), ("$id", id));
    }

    public ObjectRow? GetObject(long id)
    {
        lock (_lock)
        {
            using var cmd = Cmd("SELECT id,kind,salt,plain_size,loc FROM objects WHERE id=$id", ("$id", id));
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new ObjectRow(r.GetInt64(0), r.GetInt32(1), (byte[])r[2], r.GetInt64(3), r.IsDBNull(4) ? null : r.GetString(4));
        }
    }

    public bool CommitFile(long node, long expectedVersion, IReadOnlyList<ExtentRow> extents)
    {
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            long ok = Scalar<long>("SELECT count(*) FROM nodes WHERE id=$id AND version=$v AND state=1",
                ("$id", node), ("$v", expectedVersion));
            if (ok == 0) return false;
            Exec("DELETE FROM extents WHERE node=$id", ("$id", node));
            int seq = 0;
            foreach (var e in extents)
                Exec("INSERT INTO extents(node,seq,object,obj_offset,length) VALUES($n,$s,$o,$off,$l)",
                    ("$n", node), ("$s", seq++), ("$o", e.Object), ("$off", e.ObjOffset), ("$l", e.Length));
            Exec("UPDATE nodes SET state=0, size=$s WHERE id=$id", ("$s", extents.Sum(e => e.Length)), ("$id", node));
            tx.Commit();
            Changed();
            return true;
        }
    }

    public int MarkDeadObjects(IReadOnlySet<long> active)
    {
        lock (_lock)
        {
            var orphans = new List<long>();
            using (var cmd = Cmd("""
                SELECT id FROM objects WHERE kind=0 AND dead_since IS NULL
                AND NOT EXISTS (SELECT 1 FROM extents WHERE extents.object=objects.id)
                """))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) orphans.Add(r.GetInt64(0));
            long now = Now();
            int n = 0;
            foreach (var id in orphans.Where(id => !active.Contains(id)))
                n += Exec("UPDATE objects SET dead_since=$t WHERE id=$id", ("$t", now), ("$id", id));
            if (n > 0) Changed();
            return n;
        }
    }

    public List<(long Id, string? Location)> DeadObjects(long deadBefore)
    {
        lock (_lock)
        {
            var list = new List<(long, string?)>();
            using var cmd = Cmd("SELECT id,loc FROM objects WHERE dead_since IS NOT NULL AND dead_since<$t", ("$t", deadBefore));
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1)));
            return list;
        }
    }

    public void DeleteObjects(IEnumerable<long> ids)
    {
        lock (_lock)
        {
            using var tx = _c.BeginTransaction();
            foreach (var id in ids) Exec("DELETE FROM objects WHERE id=$id", ("$id", id));
            tx.Commit();
            Changed();
        }
    }

    public string? GetValue(string key)
    {
        lock (_lock) return Scalar<string?>("SELECT v FROM kv WHERE k=$k", ("$k", key));
    }

    public void SetValue(string key, string value)
    {
        lock (_lock) Exec("INSERT OR REPLACE INTO kv(k,v) VALUES($k,$v)", ("$k", key), ("$v", value));
        Changed();
    }

    public void BackupTo(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        lock (_lock) Exec("VACUUM INTO $p", ("$p", path));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _c.Close();
            _c.Dispose();
        }
    }

    private void Changed() => Interlocked.Increment(ref _changeGen);

    private void Touch(long dirId, long now) =>
        Exec("UPDATE nodes SET mtime=$t WHERE id=$id", ("$t", now), ("$id", dirId));

    private SqliteCommand Cmd(string sql, params (string Name, object? Value)[] args)
    {
        var cmd = _c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    private int Exec(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        return cmd.ExecuteNonQuery();
    }

    private T Scalar<T>(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        var v = cmd.ExecuteScalar();
        if (v is null || v is DBNull) return default!;
        return (T)Convert.ChangeType(v, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    private List<NodeRow> ReadNodes(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<NodeRow>();
        while (r.Read())
            list.Add(new NodeRow(
                r.GetInt64(r.GetOrdinal("id")), r.GetInt64(r.GetOrdinal("parent")), r.GetString(r.GetOrdinal("name")),
                r.GetInt64(r.GetOrdinal("is_dir")) != 0, r.GetInt64(r.GetOrdinal("size")), (uint)r.GetInt64(r.GetOrdinal("attrs")),
                r.GetInt64(r.GetOrdinal("ctime")), r.GetInt64(r.GetOrdinal("mtime")), r.GetInt64(r.GetOrdinal("atime")),
                r.GetInt32(r.GetOrdinal("state")), r.GetInt64(r.GetOrdinal("version"))));
        return list;
    }
}
