using DMSLib;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DMSToSQLite
{
    /// <summary>
    /// Loads one or more Data Mover .dat files into a SQLite database file.
    ///
    ///   DMSToSQLite [--overwrite] [--allow-failures] output.db file1.dat [file2.dat ...]
    ///
    /// Each .dat is read and loaded in turn, then released, so only one file is in memory at a
    /// time. Tables keep their database names (PS_...). A __dms_load table records, per file and
    /// table, the export's WHERE clause and the row counts, so a consumer can see what it got.
    ///
    /// Exit codes: 0 ok; 1 usage or read error; 2 rows failed to load (unless --allow-failures).
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            var overwrite = args.Contains("--overwrite");
            var allowFailures = args.Contains("--allow-failures");
            var positional = args.Where(a => !a.StartsWith("--")).ToList();
            var unknown = args.Where(a => a.StartsWith("--") && a != "--overwrite" && a != "--allow-failures").ToList();

            if (positional.Count < 2 || unknown.Count > 0)
            {
                foreach (var u in unknown) Console.Error.WriteLine($"Unknown option: {u}");
                Console.Error.WriteLine("Usage: DMSToSQLite [--overwrite] [--allow-failures] output.db file1.dat [file2.dat ...]");
                return 1;
            }

            var outputPath = Path.GetFullPath(positional[0]);
            var datPaths = positional.Skip(1).Select(Path.GetFullPath).ToList();

            foreach (var dat in datPaths.Where(p => !File.Exists(p)))
            {
                Console.Error.WriteLine($"Not found: {dat}");
                return 1;
            }

            if (File.Exists(outputPath))
            {
                if (!overwrite)
                {
                    Console.Error.WriteLine($"{outputPath} already exists. Pass --overwrite to replace it.");
                    return 1;
                }
                File.Delete(outputPath);
            }

            long totalFailed = 0;
            using (var connection = SQLConverter.OpenFile(outputPath))
            {
                CreateLoadLog(connection);

                foreach (var datPath in datPaths)
                {
                    Console.Error.WriteLine($"Reading {datPath}");
                    DMSFile file;
                    /* DMSReader writes its DDL parsing and timing chatter to stdout; keep the
                     * report clean. */
                    var stdout = Console.Out;
                    try
                    {
                        Console.SetOut(TextWriter.Null);
                        file = DMSReader.Read(datPath);
                    }
                    catch (Exception ex)
                    {
                        Console.SetOut(stdout);
                        Console.Error.WriteLine($"Could not read {datPath}: {ex.Message}");
                        return 1;
                    }
                    finally
                    {
                        Console.SetOut(stdout);
                    }

                    var report = new SQLConversionReport();
                    var progress = new Progress<float>(p => Console.Error.Write($"\r  loading {p,5:0.0}%"));
                    SQLConverter.LoadInto(connection, file.Tables, report, progress, CancellationToken.None);
                    Console.Error.WriteLine();

                    WriteLoadLog(connection, file, report);
                    PrintReport(file, report);
                    totalFailed += report.TotalFailed;

                    /* Let the file's rows go before reading the next one. */
                    file = null;
                    GC.Collect();
                }
            }

            if (totalFailed > 0)
            {
                Console.Error.WriteLine($"{totalFailed} row(s) failed to load. See the errors above and __dms_load.");
                return allowFailures ? 0 : 2;
            }

            Console.Error.WriteLine($"Done: {outputPath}");
            return 0;
        }

        private static void CreateLoadLog(SqliteConnection connection)
        {
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = @"CREATE TABLE IF NOT EXISTS __dms_load(
                    dat_file TEXT, dms_database TEXT, dms_started TEXT, dms_version TEXT,
                    record TEXT, db_name TEXT, where_clause TEXT,
                    rows_read INTEGER, rows_inserted INTEGER, rows_failed INTEGER, non_utf8_values INTEGER,
                    sample_errors TEXT, loaded_at TEXT);";
                cmd.ExecuteNonQuery();
            }
        }

        private static void WriteLoadLog(SqliteConnection connection, DMSFile file, SQLConversionReport report)
        {
            using (var transaction = connection.BeginTransaction())
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = @"INSERT INTO __dms_load VALUES(@file,@db,@started,@ver,@rec,@dbname,@where,@read,@ins,@fail,@nonutf8,@errors,@at);";
                var names = new[] { "@file", "@db", "@started", "@ver", "@rec", "@dbname", "@where", "@read", "@ins", "@fail", "@nonutf8", "@errors", "@at" };
                foreach (var n in names) cmd.Parameters.Add(new SqliteParameter(n, DBNull.Value));

                /* A record exported twice in one file shares a load result; log it once. */
                foreach (var table in file.Tables.GroupBy(t => t.DBName, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
                {
                    report.Tables.TryGetValue(table.DBName, out var result);
                    cmd.Parameters["@file"].Value = file.FileName;
                    cmd.Parameters["@db"].Value = file.Database ?? "";
                    cmd.Parameters["@started"].Value = file.Started ?? "";
                    cmd.Parameters["@ver"].Value = file.Version ?? "";
                    cmd.Parameters["@rec"].Value = table.Name;
                    cmd.Parameters["@dbname"].Value = table.DBName;
                    cmd.Parameters["@where"].Value = table.WhereClause ?? "";
                    cmd.Parameters["@read"].Value = result?.RowsRead ?? 0;
                    cmd.Parameters["@ins"].Value = result?.RowsInserted ?? 0;
                    cmd.Parameters["@fail"].Value = result?.RowsFailed ?? 0;
                    cmd.Parameters["@nonutf8"].Value = result?.NonUtf8Values ?? 0;
                    cmd.Parameters["@errors"].Value = result == null ? "" : string.Join("\n", result.SampleErrors);
                    cmd.Parameters["@at"].Value = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    cmd.ExecuteNonQuery();
                }
                transaction.Commit();
            }
        }

        private static void PrintReport(DMSFile file, SQLConversionReport report)
        {
            Console.WriteLine($"{file.FileName} (database {file.Database}, started {file.Started})");
            Console.WriteLine($"  {"TABLE",-22} {"READ",10} {"INSERTED",10} {"FAILED",8} {"NON-UTF8",9}");
            foreach (var t in report.Tables.Values.OrderBy(t => t.DBName))
            {
                Console.WriteLine($"  {t.DBName,-22} {t.RowsRead,10} {t.RowsInserted,10} {t.RowsFailed,8} {t.NonUtf8Values,9}");
                foreach (var e in t.SampleErrors)
                {
                    Console.WriteLine($"      ! {e}");
                }
            }
        }
    }
}
