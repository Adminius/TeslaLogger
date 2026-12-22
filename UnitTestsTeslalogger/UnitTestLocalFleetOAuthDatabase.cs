using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MySql.Data.MySqlClient;
using TeslaLogger;

namespace UnitTestsTeslalogger
{
    [TestClass]
    [DoNotParallelize]
    public class UnitTestLocalFleetOAuthDatabase
    {
        // Opt in only with a disposable database on a loopback forwarded port.
        // This test never uses DBHelper/application/production connection settings.
        [TestMethod]
        public void IsolatedDatabasePersistsEncryptedPairAndRejectsWrongVehicleAndStaleRefresh()
        {
            string text = Environment.GetEnvironmentVariable("LOCAL_FLEET_TEST_DB");
            if (string.IsNullOrWhiteSpace(text)) Assert.Inconclusive("Set LOCAL_FLEET_TEST_DB to an isolated localfleet_test database.");
            var config = new MySqlConnectionStringBuilder(text);
            Assert.AreEqual("127.0.0.1", config.Server);
            Assert.AreEqual("localfleet_test", config.Database);
            Assert.IsTrue(config.Port != 3306, "Use a forwarded disposable database port.");
            using var db = new MySqlConnection(text);
            db.Open();
            Execute(db, "CREATE TABLE cars (id INT PRIMARY KEY, vin VARCHAR(20), display_name VARCHAR(45), tesla_name VARCHAR(45), tesla_password VARCHAR(45), freesuc TINYINT, tesla_token TEXT, refresh_token TEXT, tesla_token_expire DATETIME, fleetAPI TINYINT)");
            Execute(db, "CREATE TABLE pos (carid INT)");
            Execute(db, "INSERT INTO pos VALUES (12)");
            var car = new LocalFleetOAuth.Vehicle { Vin = "TEST0000000000001", Name = "First" };
            var tokens = new LocalFleetOAuth.Tokens { Access = "fake-access-initial", Refresh = "fake-refresh-initial", RefreshAt = DateTime.UtcNow.AddMinutes(40) };
            int id = Persist(text, -1, car, tokens, true);
            Assert.AreEqual(13, id);
            CheckPair(db, tokens.Access, tokens.Refresh);
            Assert.ThrowsException<InvalidOperationException>(() => Persist(text, -1, car, tokens, true));
            var other = new LocalFleetOAuth.Vehicle { Vin = "TEST0000000000002", Name = "Other" };
            Assert.ThrowsException<InvalidOperationException>(() => Persist(text, id, other, tokens, false));
            CheckPair(db, tokens.Access, tokens.Refresh);
            var renewed = new LocalFleetOAuth.Tokens { Access = "fake-access-renewed", Refresh = "fake-refresh-renewed", RefreshAt = tokens.RefreshAt.AddMinutes(2) };
            Assert.AreEqual(id, Persist(text, id, car, renewed, false));
            CheckPair(db, renewed.Access, renewed.Refresh);
            Assert.ThrowsException<InvalidOperationException>(() => PersistRefresh(text, id, tokens.Refresh, tokens));
            CheckPair(db, renewed.Access, renewed.Refresh);
            PersistRefresh(text, id, renewed.Refresh, tokens);
            CheckPair(db, tokens.Access, tokens.Refresh);
            Execute(db, "CREATE TRIGGER reject_update BEFORE UPDATE ON cars FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='simulated failure'");
            Assert.ThrowsException<MySqlException>(() => PersistRefresh(text, id, tokens.Refresh, renewed));
            CheckPair(db, tokens.Access, tokens.Refresh);
        }
        private static string Encrypt(string value) => "encrypted:" + StringCipher.Encrypt(value, "isolated-test-passphrase");
        private static string Decrypt(string value) => StringCipher.Decrypt(value.Substring(10), "isolated-test-passphrase");
        private static int Persist(string db, int id, LocalFleetOAuth.Vehicle car, LocalFleetOAuth.Tokens tokens, bool free)
            => LocalFleetOAuthWeb.PersistTo(db, id, car, tokens, free, Encrypt);
        private static void PersistRefresh(string db, int id, string previous, LocalFleetOAuth.Tokens tokens)
            => LocalFleetOAuthWeb.PersistRefreshTo(db, id, previous, tokens, Encrypt, Decrypt);
        private static void Execute(MySqlConnection db, string sql)
        {
            using var command = new MySqlCommand(sql, db);
            command.ExecuteNonQuery();
        }
        private static void CheckPair(MySqlConnection db, string access, string refresh)
        {
            using var command = new MySqlCommand("SELECT tesla_token, refresh_token FROM cars", db);
            using var rows = command.ExecuteReader();
            Assert.IsTrue(rows.Read());
            StringAssert.StartsWith(rows.GetString(0), "encrypted:");
            StringAssert.StartsWith(rows.GetString(1), "encrypted:");
            Assert.AreEqual(access, Decrypt(rows.GetString(0)));
            Assert.AreEqual(refresh, Decrypt(rows.GetString(1)));
            Assert.IsFalse(rows.Read());
        }
    }
}
