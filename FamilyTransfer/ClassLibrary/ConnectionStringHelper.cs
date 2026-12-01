using System;
using System.IO;
using Newtonsoft.Json.Linq;

namespace RevitToMySQL
{
    public static class ConnectionStringHelper
    {
        private static readonly string SecretPath = @"\\picompany.ru\pikp\Dep\DR\DEV_DLLS\Новая папка\secrets.json";

        public static string GetConnectionStringFromSecretJson(string databaseName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(databaseName))
                {
                    throw new ArgumentException("Не указано имя подключения к базе данных",
                        nameof(databaseName));
                }

                if (!File.Exists(SecretPath))
                {
                    throw new FileNotFoundException("Файл secrets.json не найден по пути:", SecretPath);
                }

                string json = File.ReadAllText(SecretPath);

                JObject root = JObject.Parse(json);

                JToken connectionStrings = root["ConnectionStrings"];

                if (connectionStrings == null)
                {
                    throw new Exception("В secrets.json отсутствует секция " + "'ConnectionStrings'");
                }
                JToken connectionString = connectionStrings[databaseName];

                if (connectionString == null)
                {
                    throw new Exception("Строка подключения для базы '" + databaseName + "' не найдена в секции " + "'ConnectionStrings'");
                }

                string result = connectionString.ToString();

                if (string.IsNullOrWhiteSpace(result))
                {
                    throw new Exception("Строка подключения для базы '" + databaseName + "' пустая");
                }

                return result;
            }
            catch (Exception ex)
            {
                throw new Exception("Ошибка при чтении secrets.json " + "для таблицы '" + databaseName + "': " + ex.Message, ex);
            }
        }
    }
}
