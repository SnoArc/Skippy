using System;
using System.IO;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using LocalFiles.Mcp;

namespace LocalFiles.Mcp.Tests
{
    [TestClass]
    public class ContentIndexTransactionTests
    {
        // The batch writer calls UpsertTombstone(..., tx) inside one transaction per 25 files.
        // Any command in that method must run on that transaction, or Microsoft.Data.Sqlite throws
        // and the whole batch (and the content index run) stops.
        [TestMethod]
        public void UpsertTombstone_InsideBatchTransaction_DoesNotThrow()
        {
            string db = Path.Combine(Path.GetTempPath(), "skippy_tx_" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var conn = new SqliteConnection("Data Source=" + db))
                {
                    conn.Open();
                    var t = typeof(LocalContentIndexService);
                    var create = t.GetMethod("CreateTables", BindingFlags.NonPublic | BindingFlags.Static);
                    Assert.IsNotNull(create, "CreateTables not found");
                    create.Invoke(null, new object[] { conn });

                    var upsert = t.GetMethod("UpsertTombstone", BindingFlags.NonPublic | BindingFlags.Static);
                    Assert.IsNotNull(upsert, "UpsertTombstone not found");
                    using (var tx = conn.BeginTransaction())
                    {
                        try
                        {
                            upsert.Invoke(null, new object[] { conn, "vol", "a/b.pdf", 10L, 20L, "corrupt", 2, tx });
                        }
                        catch (TargetInvocationException ex)
                        {
                            Assert.Fail("UpsertTombstone threw inside the batch transaction: " + ex.InnerException?.Message);
                        }
                        tx.Commit();
                    }
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { File.Delete(db); } catch { }
            }
        }
    }
}
