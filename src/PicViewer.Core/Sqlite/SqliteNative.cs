using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PicViewer.Core.Sqlite;

public sealed class SqliteException : Exception
{
    public SqliteException(string message, int resultCode = 1, int extendedResultCode = 1, string? sql = null)
        : base(message)
    {
        ResultCode = resultCode;
        ExtendedResultCode = extendedResultCode;
        Sql = sql;
    }

    public int ResultCode { get; }
    public int ExtendedResultCode { get; }
    public string? Sql { get; }
}

/// <summary>
/// Minimal managed wrapper over Windows' in-box SQLite (winsqlite3.dll, SQLite 3.43 on Windows 11).
/// Connections are short lived: each operation opens its own serialized handle, which keeps the
/// WAL based catalog store thread-safe without a third-party ADO.NET dependency.
/// </summary>
public sealed class SqliteConnection : IDisposable
{
    private IntPtr _db;
    private bool _disposed;

    private SqliteConnection(IntPtr db)
    {
        _db = db;
    }

    public static SqliteConnection Open(string path, bool readOnly = false)
    {
        var flags = readOnly
            ? SqliteNative.SQLITE_OPEN_READONLY | SqliteNative.SQLITE_OPEN_FULLMUTEX
            : SqliteNative.SQLITE_OPEN_READWRITE | SqliteNative.SQLITE_OPEN_CREATE | SqliteNative.SQLITE_OPEN_FULLMUTEX;
        var filename = Encoding.UTF8.GetBytes(path + "\0");
        var rc = SqliteNative.sqlite3_open_v2(filename, out var db, flags, IntPtr.Zero);
        if (rc != SqliteNative.SQLITE_OK)
        {
            string? message = null;
            if (db != IntPtr.Zero)
            {
                try
                {
                    message = SqliteNative.ErrorMessage(db);
                    SqliteNative.sqlite3_close_v2(db);
                }
                catch (Exception)
                {
                }
            }

            throw new SqliteException($"无法打开 SQLite 数据库 '{path}'：{message ?? $"错误 {rc}"}", rc, rc);
        }

        var connection = new SqliteConnection(db);
        try
        {
            SqliteNative.Check(connection, SqliteNative.sqlite3_busy_timeout(db, 5000), "设置 busy_timeout", null);
            SqliteNative.Check(connection, SqliteNative.sqlite3_extended_result_codes(db, 1), "开启扩展错误码", null);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal IntPtr Handle => _db;

    public void Execute(string sql)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var utf8 = Encoding.UTF8.GetBytes(sql + "\0");
        var rc = SqliteNative.sqlite3_exec(_db, utf8, IntPtr.Zero, IntPtr.Zero, out var errorPointer);
        if (rc != SqliteNative.SQLITE_OK)
        {
            string? errorMessage = null;
            if (errorPointer != IntPtr.Zero)
            {
                try
                {
                    errorMessage = Marshal.PtrToStringUTF8(errorPointer);
                }
                finally
                {
                    SqliteNative.sqlite3_free(errorPointer);
                }
            }

            throw new SqliteException(errorMessage ?? SqliteNative.ErrorMessage(_db), rc, rc, sql);
        }
    }

    public SqliteStatement Prepare(string sql)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var utf8 = Encoding.UTF8.GetBytes(sql + "\0");
        var rc = SqliteNative.sqlite3_prepare_v2(_db, utf8, utf8.Length, out var statement, out _);
        if (rc != SqliteNative.SQLITE_OK)
        {
            throw SqliteNative.NewException(this, rc, sql);
        }

        return new SqliteStatement(this, statement, sql);
    }

    public int ExecuteNonQuery(string sql, params object?[] arguments)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var statement = Prepare(sql);
        statement.BindAll(arguments);
        statement.Step();
        return SqliteNative.sqlite3_changes(_db);
    }

    public long ExecuteScalarInt64(string sql, params object?[] arguments)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var statement = Prepare(sql);
        statement.BindAll(arguments);
        return statement.Step() ? statement.GetInt64(0) : 0;
    }

    public void BeginImmediate()
    {
        Execute("BEGIN IMMEDIATE");
    }

    public void BeginDeferred()
    {
        Execute("BEGIN DEFERRED");
    }

    public void Commit()
    {
        Execute("COMMIT");
    }

    public void Rollback()
    {
        try
        {
            Execute("ROLLBACK");
        }
        catch (SqliteException)
        {
        }
    }

    public async Task BackupToAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await Task.Run(() => BackupTo(destinationPath, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public void BackupTo(string destinationPath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var directory = Path.GetDirectoryName(Path.GetFullPath(destinationPath))!;
        Directory.CreateDirectory(directory);
        var temp = destinationPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var destination = SqliteConnection.Open(temp))
            {
                ObjectDisposedException.ThrowIf(destination._disposed, destination);
                var backup = SqliteNative.sqlite3_backup_init(destination._db, "main", _db, "main");
                if (backup == IntPtr.Zero)
                {
                    throw SqliteNative.NewException(destination, SqliteNative.sqlite3_errcode(destination._db), "backup_init");
                }

                try
                {
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var step = SqliteNative.sqlite3_backup_step(backup, -1);
                        if (step == SqliteNative.SQLITE_DONE)
                        {
                            break;
                        }

                        if (step is SqliteNative.SQLITE_OK or SqliteNative.SQLITE_BUSY or SqliteNative.SQLITE_LOCKED)
                        {
                            if (step is SqliteNative.SQLITE_BUSY or SqliteNative.SQLITE_LOCKED)
                            {
                                Thread.Sleep(10);
                            }

                            continue;
                        }

                        throw new SqliteException($"SQLite 备份失败（{step}）：{SqliteNative.ErrorMessage(_db)}", step, step);
                    }
                }
                finally
                {
                    var finish = SqliteNative.sqlite3_backup_finish(backup);
                    if (finish != SqliteNative.SQLITE_OK)
                    {
                        throw new SqliteException($"SQLite 备份收尾失败（{finish}）", finish, finish);
                    }
                }
            }

            File.Move(temp, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Checkpoint WAL into the main database. Returns the SQLite result code; BUSY is non-fatal.</summary>
    public int Checkpoint()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return SqliteNative.sqlite3_wal_checkpoint_v2(
            _db, IntPtr.Zero, SqliteNative.SQLITE_CHECKPOINT_TRUNCATE, out _, out _);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_db != IntPtr.Zero)
        {
            SqliteNative.sqlite3_close_v2(_db);
            _db = IntPtr.Zero;
        }
    }
}

public sealed class SqliteStatement : IDisposable
{
    private readonly SqliteConnection _connection;
    private IntPtr _statement;
    private readonly string _sql;
    private bool _disposed;

    internal SqliteStatement(SqliteConnection connection, IntPtr statement, string sql)
    {
        _connection = connection;
        _statement = statement;
        _sql = sql;
    }

    public SqliteStatement BindAll(params object?[] arguments)
    {
        for (var i = 0; i < arguments.Length; i++)
        {
            Bind(i + 1, arguments[i]);
        }

        return this;
    }

    public void Bind(int index, object? value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int rc;
        switch (value)
        {
            case null:
                rc = SqliteNative.sqlite3_bind_null(_statement, index);
                break;
            case string text:
                var bytes = Encoding.UTF8.GetBytes(text);
                rc = SqliteNative.sqlite3_bind_text(_statement, index, bytes, bytes.Length, SqliteNative.SQLITE_TRANSIENT);
                break;
            case bool boolean:
                rc = SqliteNative.sqlite3_bind_int64(_statement, index, boolean ? 1 : 0);
                break;
            case int i32:
                rc = SqliteNative.sqlite3_bind_int64(_statement, index, i32);
                break;
            case long i64:
                rc = SqliteNative.sqlite3_bind_int64(_statement, index, i64);
                break;
            case uint u32:
                rc = SqliteNative.sqlite3_bind_int64(_statement, index, u32);
                break;
            case short i16:
                rc = SqliteNative.sqlite3_bind_int64(_statement, index, i16);
                break;
            case double dbl:
                rc = SqliteNative.sqlite3_bind_double(_statement, index, dbl);
                break;
            case float flt:
                rc = SqliteNative.sqlite3_bind_double(_statement, index, flt);
                break;
            default:
                throw new ArgumentException($"不支持的 SQLite 参数类型：{value.GetType().Name}", nameof(value));
        }

        if (rc != SqliteNative.SQLITE_OK)
        {
            throw SqliteNative.NewException(_connection, rc, _sql);
        }
    }

    /// <summary>Returns true when a row is available, false when the statement is done.</summary>
    public bool Step()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var rc = SqliteNative.sqlite3_step(_statement);
        if (rc == SqliteNative.SQLITE_ROW)
        {
            return true;
        }

        if (rc == SqliteNative.SQLITE_DONE)
        {
            return false;
        }

        throw SqliteNative.NewException(_connection, rc, _sql);
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SqliteNative.sqlite3_reset(_statement);
        SqliteNative.sqlite3_clear_bindings(_statement);
    }

    public int ColumnType(int column)
    {
        return SqliteNative.sqlite3_column_type(_statement, column);
    }

    public bool IsNull(int column)
    {
        return ColumnType(column) == SqliteNative.SQLITE_NULL;
    }

    public string? GetString(int column)
    {
        if (IsNull(column))
        {
            return null;
        }

        var pointer = SqliteNative.sqlite3_column_text(_statement, column);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        var length = SqliteNative.sqlite3_column_bytes(_statement, column);
        return Marshal.PtrToStringUTF8(pointer, length);
    }

    public long GetInt64(int column)
    {
        return SqliteNative.sqlite3_column_int64(_statement, column);
    }

    public long? GetNullableInt64(int column)
    {
        return IsNull(column) ? null : GetInt64(column);
    }

    public double GetDouble(int column)
    {
        return SqliteNative.sqlite3_column_double(_statement, column);
    }

    public double? GetNullableDouble(int column)
    {
        return IsNull(column) ? null : GetDouble(column);
    }

    public long? GetNullableInt(int column)
    {
        return IsNull(column) ? null : GetInt64(column);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (_statement != IntPtr.Zero)
            {
                SqliteNative.sqlite3_finalize(_statement);
                _statement = IntPtr.Zero;
            }
        }
    }
}

internal static class SqliteNative
{
    private const string Library = "winsqlite3.dll";
    public const int SQLITE_OK = 0;
    public const int SQLITE_BUSY = 5;
    public const int SQLITE_LOCKED = 6;
    public const int SQLITE_ROW = 100;
    public const int SQLITE_DONE = 101;
    public const int SQLITE_INTEGER = 1;
    public const int SQLITE_FLOAT = 2;
    public const int SQLITE_TEXT = 3;
    public const int SQLITE_BLOB = 4;
    public const int SQLITE_NULL = 5;
    public const int SQLITE_OPEN_READONLY = 0x00000001;
    public const int SQLITE_OPEN_READWRITE = 0x00000002;
    public const int SQLITE_OPEN_CREATE = 0x00000004;
    public const int SQLITE_OPEN_FULLMUTEX = 0x00010000;
    public const int SQLITE_CHECKPOINT_TRUNCATE = 3;
    public static readonly IntPtr SQLITE_TRANSIENT = new(-1);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_close_v2(IntPtr db);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_errmsg(IntPtr db);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_errcode(IntPtr db);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_extended_errcode(IntPtr db);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_extended_result_codes(IntPtr db, int onOff);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr callbackArg, out IntPtr errorMessage);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void sqlite3_free(IntPtr pointer);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int byteCount, out IntPtr statement, out IntPtr tail);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_step(IntPtr statement);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_reset(IntPtr statement);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_clear_bindings(IntPtr statement);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_finalize(IntPtr statement);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_bind_null(IntPtr statement, int index);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_bind_int64(IntPtr statement, int index, long value);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_bind_double(IntPtr statement, int index, double value);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] value, int byteCount, IntPtr destructor);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_column_type(IntPtr statement, int column);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern long sqlite3_column_int64(IntPtr statement, int column);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern double sqlite3_column_double(IntPtr statement, int column);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr sqlite3_column_text(IntPtr statement, int column);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_column_bytes(IntPtr statement, int column);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_changes(IntPtr db);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr sqlite3_backup_init(IntPtr destination, [MarshalAs(UnmanagedType.LPUTF8Str)] string destinationName, IntPtr source, [MarshalAs(UnmanagedType.LPUTF8Str)] string sourceName);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_backup_step(IntPtr backup, int pageCount);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_backup_finish(IntPtr backup);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int sqlite3_wal_checkpoint_v2(IntPtr db, IntPtr databaseName, int mode, out int logFrameCount, out int checkpointedFrameCount);

    public static string ErrorMessage(IntPtr db)
    {
        var pointer = db == IntPtr.Zero ? IntPtr.Zero : sqlite3_errmsg(db);
        return pointer == IntPtr.Zero ? "未知 SQLite 错误" : Marshal.PtrToStringUTF8(pointer) ?? "未知 SQLite 错误";
    }

    public static void Check(SqliteConnection connection, int resultCode, string operation, string? sql)
    {
        if (resultCode != SQLITE_OK)
        {
            throw NewException(connection, resultCode, sql ?? operation);
        }
    }

    public static SqliteException NewException(SqliteConnection connection, int resultCode, string? sql)
    {
        var db = connection.Handle;
        var primary = db == IntPtr.Zero ? resultCode : sqlite3_errcode(db);
        var extended = db == IntPtr.Zero ? resultCode : sqlite3_extended_errcode(db);
        return new SqliteException(ErrorMessage(db), primary, extended, sql);
    }
}
