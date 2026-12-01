using System;
using System.Collections.Generic;
using MySql.Data.MySqlClient;
using FamilyTransfer;

namespace RevitToMySQL
{  
    public class BlockResolver
    {
        private readonly Dictionary<string, string> _map;

        public BlockResolver()
        {
            _map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        // сборка шорта    
        public static string GetBlockShortCode(string modelName)
        {
            if (string.IsNullOrWhiteSpace(modelName))
                return "-";

            string[] parts = modelName.Split('-');

            if (parts.Length < 4)
                return "-";

            return $"{parts[0].Trim()}-{parts[3].Trim()}";
        }        
        // таблица в dbed        
        public void Load()
        {
            string connectionString = ConnectionStringHelper.GetConnectionStringFromSecretJson("DBED");

            using (var connection = new MySqlConnection(connectionString))
            {
                connection.Open();

                string query = "SELECT BlockShortCode, BlockInternalGuid FROM MainTable_Blocks";

                using (var cmd = new MySqlCommand(query, connection))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0) || reader.IsDBNull(1))
                            continue;

                        string shortCode = Convert.ToString(reader.GetValue(0));
                        string guid = Convert.ToString(reader.GetValue(1));

                        if (!_map.ContainsKey(shortCode))
                            _map[shortCode] = guid;
                    }
                }
            }
        }        
        // поиск гуида         
        public string GetBlockInternalGuid(string blockShortCode)
        {
            if (string.IsNullOrEmpty(blockShortCode))
                return "-";

            return _map.TryGetValue(blockShortCode, out var guid) ? guid : "-";
        }
    }
}