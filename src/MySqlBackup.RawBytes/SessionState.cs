using System;

namespace MySqlBackup.RawBytes
{
    internal sealed class SessionState
    {
        internal static readonly string[] Names = {
            "sql_mode", "time_zone", "character_set_client", "character_set_results",
            "character_set_connection", "collation_connection", "foreign_key_checks",
            "unique_checks", "sql_notes", "sql_quote_show_create"
        };
        readonly string[] values;
        internal string Mode => values[0];
        internal SessionState(MySqlConnection connection)
        {
            var expressions = new string[Names.Length];
            for (int i = 0; i < Names.Length; i++) expressions[i] = "@@SESSION." + Names[i];
            QueryResult result = connection.Query("SELECT " + string.Join(",", expressions));
            values = new string[Names.Length];
            for (int i = 0; i < values.Length; i++) values[i] = result.Text(0, i);
        }
        internal void Restore(MySqlConnection connection)
        {
            if (!connection.IsOpen) return;
            for (int i = 0; i < Names.Length; i++)
                connection.Execute("SET SESSION " + Names[i] + "=" + (i >= 6 ? (values[i] == "1" ? "1" : "0") : SqlEncoding.Literal(values[i])));
        }
        internal static void Normalize(MySqlConnection c)
        {
            c.Execute("SET NAMES utf8mb4");
            c.Execute("SET SESSION time_zone='+00:00', sql_mode='NO_AUTO_VALUE_ON_ZERO', sql_quote_show_create=1");
        }
        internal static string Header
        {
            get
            {
                var b = new System.Text.StringBuilder();
                foreach (string name in Names) b.Append("/*!40101 SET @RAWBYTES_OLD_").Append(name).Append("=@@SESSION.").Append(name).Append(" */;\n");
                b.Append("/*!40101 SET NAMES utf8mb4 */;\n")
                 .Append("/*!40103 SET TIME_ZONE='+00:00' */;\n")
                 .Append("/*!40101 SET SQL_MODE='NO_AUTO_VALUE_ON_ZERO' */;\n")
                 .Append("/*!40014 SET FOREIGN_KEY_CHECKS=0, UNIQUE_CHECKS=0 */;\n")
                 .Append("/*!40111 SET SQL_NOTES=0 */;\n");
                return b.ToString();
            }
        }
        internal static string Footer
        {
            get
            {
                var b = new System.Text.StringBuilder();
                foreach (string name in Names) b.Append("/*!40101 SET SESSION ").Append(name).Append("=@RAWBYTES_OLD_").Append(name).Append(" */;\n");
                return b.ToString();
            }
        }
    }
}
