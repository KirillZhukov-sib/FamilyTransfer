using ClosedXML.Excel;
using MySql.Data.MySqlClient;
using FamilyTransfer;
using FamilyTransfer.Cache;
using RevitToMySQL;
using RevitToMySQL.Caching;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Policy;
using System.Threading;

namespace FamilyTransfer.Services
{
    public class Solver
    {
        public const string DefaultExcelDirectory =
            @"\\picompany.ru\pikp\Dep\DR\EN\OV\kzhukov\Project 1\спека xlsx";

        // Шаблон остаётся в исходной папке независимо от места сохранения.
        private static string ValidateExcelDirectory(string outputDirectory)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory))
                throw new InvalidOperationException("Укажите папку сохранения Excel.");

            string directory = outputDirectory.Trim();
            bool isUnc = directory.StartsWith(@"\\", StringComparison.Ordinal);
            bool isDrivePath = directory.Length >= 3 &&
                char.IsLetter(directory[0]) && directory[1] == ':' &&
                (directory[2] == '\\' || directory[2] == '/');

            if (!isUnc && !isDrivePath)
                throw new InvalidOperationException("Укажите полный путь к папке сохранения Excel.");

            directory = Path.GetFullPath(directory);
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException(
                    "Папка сохранения Excel не существует или недоступна: " + directory);

            return directory;
        }

        public static string MakeConnectionString(string DB)
        {
            return ConnectionStringHelper.GetConnectionStringFromSecretJson(DB);
        }

        // Единая точка входа для формирования Excel из FamilyTransfer.
        public static string ExportSpecification(
            string blockShortCode,
            string blockInternalGuid,
            Action<string> log,
            CancellationToken cancellationToken,
            string outputDirectory = DefaultExcelDirectory)
        {
            if (string.IsNullOrWhiteSpace(blockShortCode) ||
                string.IsNullOrWhiteSpace(blockInternalGuid))
            {
                throw new InvalidOperationException(
                    "Не удалось определить BlockShortCode или BlockInternalGuid.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            outputDirectory = ValidateExcelDirectory(outputDirectory);
            WriteLog(log, "Solver: OV11-CASE + PERF-01 + ABL-CLEAR-01 + ABL-MATCH-03 + INSULATION-DESC-01 + MOD-NONE-01 + PIPE-SIZE-01 + ORDER51-SIZE-01 + ABL-FIRST-MATCH-01");
            WriteLog(log, $"Solver DLL: {typeof(Solver).Assembly.Location}");
            WriteLog(log, $"Solver MVID: {typeof(Solver).Module.ModuleVersionId}");
            WriteLog(log, $"Папка сохранения Excel: {outputDirectory}");
            log?.Invoke("Получение волны и индекса бренд-листа...");

            // Get_WN_Big, MakeApList, BL_Cache и InsertData принимают ИМЯ БД.
            var result = Get_WN_Big("DBED", "DBEDEQU", blockShortCode);

            if (!string.Equals(result.guid, blockInternalGuid,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Не совпадают GUID блока {blockShortCode}: " +
                    $"BlockResolver = '{blockInternalGuid}', MainTable_Blocks = '{result.guid}'.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            log?.Invoke("Получение адресной программы...");
            var apList = MakeApList(blockInternalGuid, "DBEDEQU", result.wave);

            cancellationToken.ThrowIfCancellationRequested();
            log?.Invoke("Загрузка бренд-листа...");
            var brandList = BL_Cache("DBEDEQU", result.indexBL);

            cancellationToken.ThrowIfCancellationRequested();
            var addressBrandList = Completed_BL(brandList, apList);

            cancellationToken.ThrowIfCancellationRequested();
            log?.Invoke("Запись адресного бренд-листа в Test_ABL...");
            InsertData("testovk", addressBrandList, log);

            cancellationToken.ThrowIfCancellationRequested();
            log?.Invoke("Синхронизация OV1/OV11 и подготовка спецификации...");

            // SpecFiller, в отличие от методов выше, принимает строки подключения.
            string connectionString = MakeConnectionString("testovk");
            SpecFiller(connectionString, connectionString, log);

            cancellationToken.ThrowIfCancellationRequested();
            log?.Invoke("Формирование и сохранение Excel...");
            return ExportExcelInSeparateDomain(
                blockShortCode,
                connectionString,
                log,
                cancellationToken,
                outputDirectory);
        }

        private static void WriteLog(Action<string> log, string message = "")
        {
            if (log != null)
                log(message);
            else
                Console.WriteLine(message);
        }

        // ============================================================
        // Формирование Excel в отдельном AppDomain (.NET Framework).
        // Обход ошибки IsolatedStorageException при сохранении OpenXML.
        // ============================================================
        private static string ExportExcelInSeparateDomain(
            string modelName,
            string connectionString,
            Action<string> log,
            CancellationToken cancellationToken,
            string outputDirectory)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string assemblyPath = typeof(Solver).Assembly.Location;
            string assemblyDirectory = Path.GetDirectoryName(assemblyPath);

            if (string.IsNullOrWhiteSpace(assemblyDirectory))
            {
                throw new InvalidOperationException(
                    "Не удалось определить папку сборки FamilyTransfer.");
            }

            WriteLog(log, "========== СОЗДАНИЕ APPDOMAIN ДЛЯ EXCEL ==========");
            WriteLog(log, $"Основной AppDomain: {AppDomain.CurrentDomain.FriendlyName}");
            WriteLog(log, $"Папка сборки: {assemblyDirectory}");

            var setup = new AppDomainSetup
            {
                ApplicationBase = assemblyDirectory
            };

            // Идентификационные данные для IsolatedStorage.
            var evidence = new Evidence();
            evidence.AddHostEvidence(new Zone(SecurityZone.MyComputer));

            AppDomain excelDomain = null;
            bool excelCompleted = false;

            try
            {
                excelDomain = AppDomain.CreateDomain(
                    "FamilyTransfer.ExcelExport",
                    evidence,
                    setup);

                WriteLog(log, $"Создан AppDomain: {excelDomain.FriendlyName}");
                cancellationToken.ThrowIfCancellationRequested();

                var worker = (ExcelDomainWorker)
                    excelDomain.CreateInstanceFromAndUnwrap(
                        assemblyPath,
                        typeof(ExcelDomainWorker).FullName);

                // Делегат ViewModel остаётся в основном домене.
                var logger = new ExcelDomainLogger(log);

                cancellationToken.ThrowIfCancellationRequested();

                string outputPath = worker.Run(
                    modelName,
                    connectionString,
                    logger,
                    outputDirectory);

                excelCompleted = true;
                WriteLog(log, $"Excel успешно сформирован: {outputPath}");
                return outputPath;
            }
            finally
            {
                if (excelDomain != null)
                {
                    try
                    {
                        AppDomain.Unload(excelDomain);
                        WriteLog(log, "AppDomain для Excel выгружен.");
                    }
                    catch (CannotUnloadAppDomainException ex)
                    {
                        // Не скрываем исходную ошибку экспорта, если она была.
                        // Если файл сохранён, его путь всё равно возвращается.
                        WriteLog(log, "ВНИМАНИЕ: не удалось выгрузить AppDomain для Excel. " +
                            $"Файл сформирован: {excelCompleted}. {ex.Message}");
                    }
                }
            }
        }

        #region 1. Получение WaveNumber, BlockInternalGuid, индекса бренд листа
        public static (string guid, int? wave, int? indexBL) Get_WN_Big(string DB1, string DB2, string modelName)
        {
            int? wavenumber = null;
            string blockinternalguid = null;
            int? index = null;

            string connstring1 = MakeConnectionString(DB1);
            using (MySqlConnection conn1 = new MySqlConnection(connstring1))
            {
                conn1.Open();
                string query = @"SELECT BlockInternalGuid, WaveNumber
                            FROM DBED.MainTable_Blocks
                            WHERE BlockShortCode = @modelName
                            LIMIT 1";
                using (var cmd = new MySqlCommand(query, conn1))
                {
                    cmd.Parameters.AddWithValue("@modelName", modelName);
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            blockinternalguid = reader.IsDBNull(0) ? "" : Convert.ToString(reader.GetValue(0));
                            wavenumber = reader.IsDBNull(1) ? (int?)null : Convert.ToInt32(reader.GetValue(1));
                        }
                    }
                }
            }
            string connstring2 = MakeConnectionString(DB2);
            using (MySqlConnection conn2 = new MySqlConnection(connstring2))
            {
                conn2.Open();
                string query = @"SELECT guid_ov1
                            FROM DBEDEQU.Waves_BLTable_Belonging
                            WHERE wave_number = @wavenumber
                            LIMIT 1";
                using (var cmd = new MySqlCommand(query, conn2))
                {
                    cmd.Parameters.AddWithValue("@wavenumber", wavenumber);
                    index = Convert.ToInt32(cmd.ExecuteScalar());
                }
            }
            return (blockinternalguid, wavenumber, index);
        }
        #endregion

        #region 2. Выгрузка адресной программы с получением id типа элемента
        public static List<(string element, string brend, int? pos_id)> MakeApList(string guid, string DB, int? wavenumber) //перебить на словарь?
        {
            if (!wavenumber.HasValue)
                throw new ArgumentNullException(nameof(wavenumber), "Для блока не найден номер волны.");

            string connstring1 = MakeConnectionString(DB);
            //var result = new Dictionary<string, string>();

            var result = new List<(string element, string brend, int? pos_id)>();
            var pos_index = new Dictionary<string, int?>();

            using (MySqlConnection conn = new MySqlConnection(connstring1))
            {
                conn.Open();
                string query0 = @"SELECT position_id, 
                                    position_ftype_code,
                                    position_construction_code, 
                                    position_connector1_code, 
                                    position_connector2_code
                            FROM DBEDEQU.Equip_positions_pipes";
                using (MySqlCommand cmd = new MySqlCommand(query0, conn))
                {
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string part1 = reader.IsDBNull(1) ? "" : reader.GetString(1);
                            string part2 = reader.IsDBNull(2) ? "" : reader.GetString(2);
                            string part3 = reader.IsDBNull(3) ? "" : reader.GetString(3);
                            string part4 = reader.IsDBNull(4) ? "" : reader.GetString(4);
                            string key = part1 + "_" + part2 + "_" + part3 + "-" + part4;
                            int? pos_id = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                            pos_index[key] = pos_id;
                        }
                    }
                }

                string wave = wavenumber.Value.ToString();

                string query1 = $@"SELECT * 
                            FROM DBEDEQU.AP_Table_wave_{wave} 
                            WHERE BlockInternalGuid = @guid
                            LIMIT 1";
                using (MySqlCommand cmd = new MySqlCommand(query1, conn))
                {
                    cmd.Parameters.AddWithValue("@guid", guid);
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            for (int i = 1; i < reader.FieldCount; i++)//сделать поуниверсальнее, чтобы код сам понимал где нужные колонки
                            {
                                string element = reader.GetName(i);
                                element = System.Text.RegularExpressions.Regex.Replace(element, @"^[0-9]+_", "");
                                string brend = reader.IsDBNull(i) ? "нет производителя" : reader.GetString(i);
                                int? indexpos = pos_index.TryGetValue(element, out var foundPos) ? foundPos : 0;
                                result.Add((element, brend, indexpos));
                            }
                        }
                    }
                }
            }
            return result;
        }
        #endregion

        #region 3. Получение изначального БЛ
        public static List<AdressBrendListElements> BL_Cache(string DB, int? index_BL)
        {
            var result = new List<AdressBrendListElements>();

            string connstring = MakeConnectionString(DB);
            using (MySqlConnection conn = new MySqlConnection(connstring))
            {
                conn.Open();
                string query = @"SELECT id, GUID, pipes_manufacturer, pipes_article,
                                    pipes_position_id, pipes_size, pipes_modification,
                                    pipes_workpressure
                            FROM DBEDEQU.Equip_BLTable_Pipes
                            WHERE GUID = @index";
                using (MySqlCommand cmd = new MySqlCommand(query, conn))
                {
                    cmd.Parameters.AddWithValue("@index", index_BL);
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            result.Add(new AdressBrendListElements
                            {
                                id = reader.IsDBNull(0) ? (int?)null : Convert.ToInt32(reader.GetValue(0)),
                                GUID = reader.IsDBNull(1) ? (int?)null : Convert.ToInt32(reader.GetValue(1)),
                                pipes_manufacturer = reader.IsDBNull(2) ? "" : reader.GetString(2),
                                pipes_article = reader.IsDBNull(3) ? "" : reader.GetString(3),
                                pipes_position_id = reader.IsDBNull(4) ? (int?)null : Convert.ToInt32(reader.GetValue(4)),
                                pipes_size = reader.IsDBNull(5) ? "" : reader.GetString(5),
                                pipes_modification = reader.IsDBNull(6) ? "" : reader.GetString(6),
                                pipes_workpressure = reader.IsDBNull(7) ? "" : reader.GetString(7),
                            });
                        }
                    }
                }
            }
            //var x = result.GroupBy(x=>(x.pipes_position_id, x.pipes_size));
            //return x;
            return result;
        }
        #endregion

        #region 4. Корректировка изначального БЛ под АП
        public static List<AdressBrendListElements> Completed_BL(
        List<AdressBrendListElements> BLcache,
        List<(string element, string brend, int? pos_id)> AP)
        {
            var brandsByPosition = AP
                .Where(x => x.pos_id.GetValueOrDefault() != 0
                    && !string.IsNullOrWhiteSpace(x.brend)
                    && x.brend != "нет производителя")
                .GroupBy(x => x.pos_id.GetValueOrDefault())
                .ToDictionary(
                    group => group.Key,
                    group => new HashSet<string>(
                        group.Select(x => x.brend),
                        StringComparer.Ordinal));

            return BLcache
                .Where(item =>
                    !brandsByPosition.TryGetValue(
                        item.pipes_position_id.GetValueOrDefault(),
                        out var allowedBrands)
                    || allowedBrands.Contains(item.pipes_manufacturer))
                .ToList();
        }
        #endregion

        #region 5. Занесение адресного бренд листа в таблицу MYSQL
        public static void InsertData(string DB, List<AdressBrendListElements> abl, Action<string> log = null)
        {
            int deletedCount = 0;
            int insertedCount = 0;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            string connstring = MakeConnectionString(DB);

            using (MySqlConnection conn = new MySqlConnection(connstring))
            {
                conn.Open();
                // Очистка и запись — одна транзакция.
                using (var transaction = conn.BeginTransaction())
                {
                    deletedCount = ClearTestABL(conn, transaction);

                    string query = @"INSERT INTO testovk.Test_ABL
                            (GUID, 
                            pipes_manufacturer,
                            pipes_article,
                            pipes_position_id,
                            pipes_size,
                            pipes_modification,
                            pipes_workpressure)
                            VALUES
                            (@guid,
                            @pipes_manufacturer,
                            @pipes_article,
                            @pipes_position_id,
                            @pipes_size,
                            @pipes_modification,
                            @pipes_workpressure)";

                    foreach (var a in abl)
                    {
                        using (MySqlCommand cmd = new MySqlCommand(query, conn, transaction))
                        {
                            cmd.Parameters.AddWithValue("@guid", a.GUID ?? 0);
                            cmd.Parameters.AddWithValue("@pipes_manufacturer", a.pipes_manufacturer ?? "");
                            cmd.Parameters.AddWithValue("@pipes_article", a.pipes_article ?? "");
                            cmd.Parameters.AddWithValue("@pipes_position_id", a.pipes_position_id ?? 0);
                            cmd.Parameters.AddWithValue("@pipes_size", a.pipes_size ?? "");
                            cmd.Parameters.AddWithValue("@pipes_modification", a.pipes_modification ?? "");
                            cmd.Parameters.AddWithValue("@pipes_workpressure", a.pipes_workpressure ?? "");
                            insertedCount += cmd.ExecuteNonQuery();
                        }
                    }

                    transaction.Commit();
                }
            }

            timer.Stop();
            WriteLog(log, $"Test_ABL: удалено старых записей: {deletedCount}");
            WriteLog(log, $"Test_ABL: добавлено актуальных записей: {insertedCount}");
            WriteLog(log, $"[PERF ABL] Очистка и запись Test_ABL: {timer.Elapsed.TotalSeconds:F3} сек.");
        }

        private static int ClearTestABL(MySqlConnection conn, MySqlTransaction transaction)
        {
            using (var cmd = new MySqlCommand(
                "DELETE FROM testovk.Test_ABL;", conn, transaction))
            {
                return cmd.ExecuteNonQuery();
            }
        }
        #endregion

        // Извлекаем первое число из Size: диаметр без символа ⌀ и толщины стенки.
        // Поддерживаем старый формат, целые и дробные диаметры.
        private static string GetDiameter(string size)
        {
            var match = System.Text.RegularExpressions.Regex.Match(
                size ?? "", @"^\s*(?:⌀\s*)?([0-9]+(?:[.,][0-9]+)?)");

            return match.Success
                ? match.Groups[1].Value.Replace(',', '.')
                : "";
        }

        #region 6. Подготовка БД спеки в mysql для выгрузки в xlsx     
        public static void SpecFiller(string ov11ConnStr, string testAblConnStr, Action<string> log = null)
        {
            var specStepTimer = System.Diagnostics.Stopwatch.StartNew();

            void LogSpecStep(string name)
            {
                specStepTimer.Stop();
                WriteLog(log, $"[PERF OV11] {name}: {specStepTimer.Elapsed.TotalSeconds:F3} сек.");
                specStepTimer.Restart();
            }

            // Безопасное получение строкового значения из БД
            string ReadString(MySqlDataReader reader, int index)
            {
                return reader.IsDBNull(index)
                    ? ""
                    : Convert.ToString(
                        reader.GetValue(index),
                        CultureInfo.InvariantCulture) ?? "";
            }

            // ============================================================
            // 1. Словарь производителей и артикулов из Test_ABL
            // ============================================================

            // Храним все записи по PositionID, а не только первую.
            var lookup = new Dictionary<int, List<(
                string Man, string Art, string Size, string Modification, string WorkPressure)>>();

            int matchedSingle = 0;
            int matchedExact = 0;
            int missingPosition = 0;
            int missingExact = 0;
            int multipleExactMatches = 0;
            int loggedMatchWarnings = 0;
            const int maxMatchWarnings = 10;

            void LogMatchWarning(string message)
            {
                // Ограничиваем объём диагностики, чтобы не переполнять лог.
                if (loggedMatchWarnings < maxMatchWarnings)
                {
                    WriteLog(log, message);
                    loggedMatchWarnings++;
                }
            }

            using (var conn = new MySqlConnection(testAblConnStr))
            {
                conn.Open();

                string query = @"
            SELECT pipes_position_id,
                   pipes_manufacturer,
                   pipes_article,
                   pipes_size,
                   pipes_modification,
                   pipes_workpressure
            FROM testovk.Test_ABL
            ORDER BY id;";

                using (var cmd = new MySqlCommand(query, conn))
                using (var reader = cmd.ExecuteReader())
                {

                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0))
                            continue;

                        int key = reader.GetInt32(0);

                        if (!lookup.TryGetValue(key, out var variants))
                        {
                            variants = new List<(
                                string Man, string Art, string Size, string Modification, string WorkPressure)>();
                            lookup.Add(key, variants);
                        }

                        variants.Add((
                            ReadString(reader, 1),
                            ReadString(reader, 2),
                            ReadString(reader, 3).Trim(),
                            ReadString(reader, 4).Trim(),
                            ReadString(reader, 5).Trim()));
                    }
                }
            }

            LogSpecStep("Чтение Test_ABL");

            // ============================================================
            // 2. Словарь наименований и единиц измерения
            // ============================================================

            var posLookup = new Dictionary<int, (string Name, string Units)>();

            using (var conn = new MySqlConnection(ov11ConnStr))
            {
                conn.Open();

                string query = @"
            SELECT position_id,
                   position_name,
                   position_units
            FROM DBEDEQU.Equip_positions_pipes
            ORDER BY position_id;";

                using (var cmd = new MySqlCommand(query, conn))
                using (var reader = cmd.ExecuteReader())
                {

                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0))
                            continue;

                        int key = reader.GetInt32(0);

                        if (!posLookup.ContainsKey(key))
                        {
                            posLookup[key] = (
                                ReadString(reader, 1),
                                ReadString(reader, 2)
                            );
                        }
                    }
                }
            }

            LogSpecStep("Справочник наименований и единиц");

            // ============================================================
            // 3. Справочники размеров арматуры
            // pipe_armature_model -> pipe_size_inches / pipe_armature_size
            // ============================================================

            var sizeLookup = new Dictionary<int, string>();
            var armatureSizeLookup = new Dictionary<int, HashSet<string>>();

            using (var conn = new MySqlConnection(ov11ConnStr))
            {
                conn.Open();

                string query = @"
            SELECT pipe_armature_model,
                   pipe_size_inches,
                   pipe_armature_size
            FROM DBEDEQU.sup_Equip_pipes_sizes
            WHERE pipe_armature_model > 0;";

                using (var cmd = new MySqlCommand(query, conn))
                using (var reader = cmd.ExecuteReader())
                {

                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0))
                            continue;

                        int key = reader.GetInt32(0);

                        // Загружаем обычные размеры независимо от наличия дюймовых.
                        string armatureSize = ReadString(reader, 2).Trim();
                        if (!string.IsNullOrWhiteSpace(armatureSize))
                        {
                            if (!armatureSizeLookup.TryGetValue(key, out var armatureSizes))
                            {
                                armatureSizes = new HashSet<string>(StringComparer.Ordinal);
                                armatureSizeLookup.Add(key, armatureSizes);
                            }

                            armatureSizes.Add(armatureSize);
                        }

                        // Прежняя обработка дюймовых размеров.
                        string inches = ReadString(reader, 1).Trim();

                        if (string.IsNullOrWhiteSpace(inches))
                            continue;

                        if (sizeLookup.TryGetValue(key, out var existing)
                            && existing != inches)
                        {
                            throw new InvalidOperationException(
                                $"Для pipe_armature_model = {key} " +
                                "найдено несколько разных дюймовых размеров.");
                        }

                        sizeLookup[key] = inches;
                    }
                }
            }

            WriteLog(log, $"Справочник pipe_armature_size: моделей загружено: {armatureSizeLookup.Count}");
            LogSpecStep("Справочники обычных и дюймовых размеров");

            // ============================================================
            // 4. Синхронизация OV11 с OV1
            // ============================================================

            using (var conn = new MySqlConnection(ov11ConnStr))
            {
                conn.Open();

                using (var transaction = conn.BeginTransaction(
                    System.Data.IsolationLevel.RepeatableRead))
                {

                    RefreshOv11(conn, transaction, log);
                    LogSpecStep("Подключение и синхронизация OV1 → OV11");

                    // RowId имеет тип BIGINT UNSIGNED, поэтому используем ulong

                    var toUpdate = new List<(
                        ulong RowId,
                        string Man,
                        string Art,
                        string Desc,
                        string Units)>();

                    string selectQuery = @"
            SELECT RowId,
                   PositionID,
                   `Size`,
                   Modification,
                   WorkPressure,
                   WipCode,
                   `Order`
            FROM testovk.OV11;";

                    using (var cmd = new MySqlCommand(
                        selectQuery, conn, transaction))
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            ulong rowId = reader.GetUInt64(0);

                            string wipCode = ReadString(reader, 5);
                            string order = ReadString(reader, 6).Trim();

                            // Если PositionID отсутствует

                            if (reader.IsDBNull(1))
                            {
                                missingPosition++;
                                toUpdate.Add((
                                    rowId,
                                    "не найдено",
                                    "не найдено",
                                    "не найдено",
                                    "не найдено"));

                                continue;
                            }

                            int posId = reader.GetInt32(1);

                            string size = ReadString(reader, 2);
                            string modification = ReadString(reader, 3);
                            string workPressure = ReadString(reader, 4);

                            // --------------------------------------------
                            // 4.1. Производитель и артикул
                            // --------------------------------------------

                            string man = "не найдено";
                            string art = "не найдено";

                            if (!lookup.TryGetValue(posId, out var variants))
                            {
                                missingPosition++;
                            }
                            else if (variants.Count == 1)
                            {
                                // Одна запись: сохраняем прежний алгоритм.
                                man = variants[0].Man;
                                art = variants[0].Art;
                                matchedSingle++;
                            }
                            else
                            {
                                // Несколько записей: сравниваем размер, модификацию и давление.
                                string matchSize = size.Trim();
                                bool usePipeDiameter = false;

                                // Особый подбор размера для PositionID 208 и 209
                                if (posId == 208 || posId == 209)
                                {
                                    int slashIndex = matchSize.LastIndexOf('/');

                                    if (slashIndex >= 0 && slashIndex < matchSize.Length - 1)
                                    {
                                        matchSize = matchSize.Substring(slashIndex + 1).Trim();
                                    }
                                }

                                // Трубы: позиция 19 или новый формат ⌀диаметрxтолщина.
                                else if (posId == 19 ||
                                    (matchSize.StartsWith("\u2300", StringComparison.Ordinal) &&
                                     matchSize.IndexOf('x') >= 0))
                                {
                                    usePipeDiameter = true;
                                    matchSize = GetDiameter(matchSize);
                                }

                                string matchModification = modification.Trim();
                                string matchPressure = workPressure.Trim();

                                var matches = variants
                                    .Where(x =>
                                        (!usePipeDiameter || matchSize.Length > 0) &&
                                        string.Equals(x.Size, matchSize, StringComparison.Ordinal) &&
                                        string.Equals(x.Modification, matchModification, StringComparison.Ordinal) &&
                                        string.Equals(x.WorkPressure, matchPressure, StringComparison.Ordinal))
                                    .ToList();

                                if (matches.Count > 0)
                                {
                                    // Записи Test_ABL загружены в порядке ORDER BY id.
                                    // При нескольких точных совпадениях берём первое,
                                    // в том числе если производитель и артикул одинаковы.
                                    man = matches[0].Man;
                                    art = matches[0].Art;
                                    matchedExact++;

                                    if (matches.Count > 1)
                                    {
                                        multipleExactMatches++;
                                        // Предупреждения о нескольких совпадениях не ограничиваем.
                                        WriteLog(log,
                                            $"ВНИМАНИЕ: Test_ABL: найдено несколько точных совпадений ({matches.Count}). " +
                                            $"RowId = {rowId}, PositionID = {posId}, WipCode = '{wipCode}', " +
                                            $"Size = '{size}', MatchSize = '{matchSize}', Modification = '{modification}', WorkPressure = '{workPressure}'. " +
                                            $"Выбрана первая запись по id: производитель = '{man}', артикул = '{art}'.");
                                    }
                                }
                                else
                                {
                                    missingExact++;
                                    LogMatchWarning(
                                        $"Test_ABL: не найдено совпадение по Size, Modification и WorkPressure. " +
                                        $"RowId = {rowId}, PositionID = {posId}, " +
                                        $"Size = '{size}', MatchSize = '{matchSize}', Modification = '{modification}', WorkPressure = '{workPressure}'.");
                                }
                            }

                            // --------------------------------------------
                            // 4.2. Наименование и единицы измерения
                            // --------------------------------------------

                            string desc = "не найдено";
                            string units = "не найдено";

                            if (posLookup.TryGetValue(posId, out var pv))
                            {
                                desc = pv.Name;
                                units = pv.Units;

                                // ----------------------------------------
                                // 4.3. Получение дюймового размера
                                // ----------------------------------------

                                string sizeInches = "";

                                if (desc.Contains("$size_inches$"))
                                {
                                    if (int.TryParse(
                                            size.Trim(),
                                            NumberStyles.Integer,
                                            CultureInfo.InvariantCulture,
                                            out int numericSize)
                                        && sizeLookup.TryGetValue(
                                            numericSize,
                                            out var inches))
                                    {
                                        sizeInches = inches;
                                    }
                                    else
                                    {
                                        sizeInches =
                                            $"[размер {size} не найден]";

                                        WriteLog(log,
                                            $"Не найден дюймовый размер: " +
                                            $"RowId = {rowId}, " +
                                            $"WipCode = {wipCode}, " +
                                            $"Size = {size}");
                                    }
                                }

                                // ----------------------------------------
                                // 4.4. Замена ключей в position_name
                                // ----------------------------------------

                                // При Modification = "нет" убираем маркер и два символа перед ним.
                                if (string.Equals(modification.Trim(), "нет",
                                        StringComparison.OrdinalIgnoreCase))
                                {
                                    const string modificationToken = "$modification$";
                                    int tokenIndex;

                                    while ((tokenIndex = desc.LastIndexOf(
                                        modificationToken, StringComparison.Ordinal)) >= 0)
                                    {
                                        int startIndex = Math.Max(0, tokenIndex - 2);
                                        int length = tokenIndex - startIndex + modificationToken.Length;
                                        desc = desc.Remove(startIndex, length);
                                    }
                                }

                                // Для изоляции: первый $size$ — диаметр трубы,
                                // второй $size$ — толщина изоляции.
                                if (posId == 208 || posId == 209)
                                {
                                    string[] sizeParts = size.Split('/');
                                    string[] descParts = desc.Split(
                                        new[] { "$size$" }, StringSplitOptions.None);

                                    if (sizeParts.Length == 2 &&
                                        !string.IsNullOrWhiteSpace(sizeParts[0]) &&
                                        !string.IsNullOrWhiteSpace(sizeParts[1]) &&
                                        descParts.Length == 3)
                                    {
                                        desc = descParts[0] + sizeParts[0].Trim() +
                                               descParts[1] + sizeParts[1].Trim() +
                                               descParts[2];
                                    }
                                }

                                // Для Order с префиксом 51 подставляем размер из справочника.
                                // Исходный Size и подбор артикулов не изменяем.
                                // Изоляция с двумя уже обработанными токенами сюда не попадает.
                                string displaySize = size;

                                if (order.StartsWith("51", StringComparison.Ordinal) &&
                                    desc.Contains("$size$"))
                                {
                                    if (int.TryParse(
                                            size.Trim(),
                                            NumberStyles.Integer,
                                            CultureInfo.InvariantCulture,
                                            out int armatureModel) &&
                                        armatureSizeLookup.TryGetValue(
                                            armatureModel, out var armatureSizes))
                                    {
                                        if (armatureSizes.Count == 1)
                                        {
                                            displaySize = armatureSizes.Single();
                                        }
                                        else
                                        {
                                            WriteLog(log,
                                                $"Order 51: неоднозначный pipe_armature_size. " +
                                                $"RowId = {rowId}, WipCode = {wipCode}, " +
                                                $"Order = {order}, Size = '{size}'. " +
                                                "Использован исходный Size.");
                                        }
                                    }
                                    else
                                    {
                                        WriteLog(log,
                                            $"Order 51: не найден pipe_armature_size. " +
                                            $"RowId = {rowId}, WipCode = {wipCode}, " +
                                            $"Order = {order}, Size = '{size}'. " +
                                            "Использован исходный Size.");
                                    }
                                }

                                desc = desc
                                    .Replace("$size$", displaySize)
                                    .Replace("$modification$", modification)
                                    .Replace("$nominal_pressure$", workPressure)
                                    .Replace("$size_inches$", sizeInches);
                            }

                            // Добавляем данные для обновления по RowId

                            toUpdate.Add((
                                rowId,
                                man,
                                art,
                                desc,
                                units));
                        }
                    }

                    LogSpecStep($"Чтение OV11 и расчёт {toUpdate.Count} строк");
                    WriteLog(log, "========== ПОДБОР БРЕНДА И АРТИКУЛА ==========");
                    WriteLog(log, $"Test_ABL: подобрано по единственной записи: {matchedSingle}");
                    WriteLog(log, $"Test_ABL: подобрано по Size, Modification и WorkPressure: {matchedExact}");
                    WriteLog(log, $"Test_ABL: PositionID отсутствует или не найден: {missingPosition}");
                    WriteLog(log, $"Test_ABL: нет точного совпадения: {missingExact}");
                    WriteLog(log, $"Test_ABL: строк OV11 с несколькими точными совпадениями (выбрана первая запись): {multipleExactMatches}");
                    if (missingExact > loggedMatchWarnings)
                    {
                        WriteLog(log, $"Test_ABL: дополнительные предупреждения не выведены: " +
                            $"{missingExact - loggedMatchWarnings}");
                    }
                    WriteLog(log, "============================================");

                    // ========================================================
                    // 5. Пакетное обновление OV11 исключительно по RowId
                    // ========================================================

                    // UPDATE CASE: пакетное обновление без создания таблиц.
                    var batchTimer = System.Diagnostics.Stopwatch.StartNew();
                    const int batchSize = 500;
                    int batchCount = 0;

                    for (int offset = 0; offset < toUpdate.Count; offset += batchSize)
                    {
                        int count = Math.Min(batchSize, toUpdate.Count - offset);
                        var ids = new List<string>(count);
                        var manCases = new List<string>(count);
                        var artCases = new List<string>(count);
                        var descCases = new List<string>(count);
                        var unitsCases = new List<string>(count);

                        using (var cmd = new MySqlCommand())
                        {
                            cmd.Connection = conn;
                            cmd.Transaction = transaction;

                            for (int i = 0; i < count; i++)
                            {
                                var item = toUpdate[offset + i];
                                string suffix = i.ToString(CultureInfo.InvariantCulture);
                                string pId = "@id" + suffix;
                                string pMan = "@man" + suffix;
                                string pArt = "@art" + suffix;
                                string pDesc = "@desc" + suffix;
                                string pUnits = "@units" + suffix;

                                ids.Add(pId);
                                manCases.Add("WHEN " + pId + " THEN " + pMan);
                                artCases.Add("WHEN " + pId + " THEN " + pArt);
                                descCases.Add("WHEN " + pId + " THEN " + pDesc);
                                unitsCases.Add("WHEN " + pId + " THEN " + pUnits);

                                cmd.Parameters.Add(pId, MySqlDbType.UInt64).Value = item.RowId;
                                cmd.Parameters.Add(pMan, MySqlDbType.VarChar).Value = item.Man;
                                cmd.Parameters.Add(pArt, MySqlDbType.VarChar).Value = item.Art;
                                cmd.Parameters.Add(pDesc, MySqlDbType.Text).Value = item.Desc;
                                cmd.Parameters.Add(pUnits, MySqlDbType.VarChar).Value = item.Units;
                            }

                            cmd.CommandText = "UPDATE testovk.OV11 SET " +
                                "pipes_manufacturer = CASE RowId " + string.Join(" ", manCases) +
                                " ELSE pipes_manufacturer END, " +
                                "pipes_article = CASE RowId " + string.Join(" ", artCases) +
                                " ELSE pipes_article END, " +
                                "position_description = CASE RowId " + string.Join(" ", descCases) +
                                " ELSE position_description END, " +
                                "position_units = CASE RowId " + string.Join(" ", unitsCases) +
                                " ELSE position_units END " +
                                "WHERE RowId IN (" + string.Join(", ", ids) + ");";

                            cmd.ExecuteNonQuery();
                        }

                        batchCount++;
                    }

                    WriteLog(log, $"OV11: UPDATE CASE, строк: {toUpdate.Count}, " +
                        $"пакетов: {batchCount}, время: {batchTimer.Elapsed.TotalSeconds:F2} сек.");

                    transaction.Commit();
                    batchTimer.Stop();

                    WriteLog(log,
                        $"OV11: пакетное обновление и Commit: {batchTimer.Elapsed.TotalSeconds:F2} сек.");

                    WriteLog(log,
                        $"Обработка OV11 завершена. " +
                        $"Обработано записей: {toUpdate.Count}");
                }
            }
        }
        #endregion


        #region 7. Создание файла xlsx со спекой

        public static string XslxMaker(
            string modelName,
            Action<string> log = null,
            string connectionString = null,
            string outputDirectory = DefaultExcelDirectory)
        {
            string templatePath = Path.Combine(DefaultExcelDirectory, "шаблон.xlsx");
            string outputPath = Path.Combine(outputDirectory, modelName + ".xlsx");

            var excelStepTimer = System.Diagnostics.Stopwatch.StartNew();

            void LogExcelStep(string name)
            {
                excelStepTimer.Stop();
                WriteLog(log, $"[PERF XLSX] {name}: {excelStepTimer.Elapsed.TotalSeconds:F3} сек.");
                excelStepTimer.Restart();
            }

            using (var workbook = new XLWorkbook(templatePath))
            {
                LogExcelStep("Открытие шаблона XLWorkbook");

                var ws = workbook.Worksheet("Оригинал");

                string connStr = connectionString
                    ?? MakeConnectionString("testovk");

                int row = 2;
                int exportedCount = 0;
                int excludedParentsCount = 0;

                int transferredBendsCount = 0;
                decimal transferredBendsAmount = 0;

                const int pipePositionId = 19;
                const int bendPositionId = 217;

                // Безопасное получение строковых значений из MySQL

                string ReadString(MySqlDataReader reader, int index)
                {
                    return reader.IsDBNull(index)
                        ? ""
                        : Convert.ToString(
                            reader.GetValue(index),
                            CultureInfo.InvariantCulture) ?? "";
                }

                // ============================================================
                // 1. Справочник главных групп и подгрупп систем
                // ============================================================

                var systemLookup = new Dictionary<string, (
                    string Group,
                    string SubGroup,
                    uint GroupOrder,
                    uint SubGroupOrder,
                    int SubGroupId)>(StringComparer.OrdinalIgnoreCase);

                using (var conn = new MySqlConnection(connStr))
                {
                    conn.Open();

                    string query = @"
            SELECT
                sysglobal_pipe_name,
                syspart_pipe_name,
                sysglobal_pipe_order,
                syspart_pipe_order,
                syspart_pipe_id,
                syspart_pipe_code
            FROM DBEDCLC.system_pipes_parts
            ORDER BY
                sysglobal_pipe_order,
                syspart_pipe_order,
                syspart_pipe_id;";

                    using (var cmd = new MySqlCommand(query, conn))
                    using (var reader = cmd.ExecuteReader())
                    {

                        while (reader.Read())
                        {
                            string group = ReadString(reader, 0).Trim();
                            string subGroup = ReadString(reader, 1).Trim();

                            uint groupOrder = reader.IsDBNull(2)
                                ? uint.MaxValue
                                : reader.GetUInt32(2);

                            uint subGroupOrder = reader.IsDBNull(3)
                                ? uint.MaxValue
                                : reader.GetUInt32(3);

                            int subGroupId = reader.GetInt32(4);

                            string systemCodes = ReadString(reader, 5);

                            string[] codes = systemCodes.Split(
                                new[] { ',' },
                                StringSplitOptions.RemoveEmptyEntries);

                            foreach (string code in codes)
                            {
                                string systemName = code.Trim();

                                if (string.IsNullOrWhiteSpace(systemName))
                                    continue;

                                // Проверяем повторение систем

                                if (systemLookup.TryGetValue(
                                        systemName, out var existing)
                                    && (existing.Group != group
                                        || existing.SubGroup != subGroup))
                                {
                                    throw new InvalidOperationException(
                                        $"Система '{systemName}' относится " +
                                        $"к нескольким подгруппам. " +
                                        $"Первая: '{existing.SubGroup}'. " +
                                        $"Вторая: '{subGroup}'.");
                                }

                                systemLookup[systemName] = (
                                    group,
                                    subGroup,
                                    groupOrder,
                                    subGroupOrder,
                                    subGroupId);
                            }
                        }
                    }
                }

                WriteLog(log,
                    $"Загружено кодов систем: {systemLookup.Count}");
                LogExcelStep("Чтение групп систем");

                // ============================================================
                // 2. Справочник категорий по PositionID
                //
                // PositionID -> (CategoryId, CategoryName)
                // ============================================================

                var categoryLookup = new Dictionary<int, (
                    int CategoryId,
                    string CategoryName)>();

                using (var conn = new MySqlConnection(connStr))
                {
                    conn.Open();

                    string query = @"
            SELECT
                id,
                pipe_category_name,
                position_id
            FROM testovk.Categories_pipes_parts
            ORDER BY id;";

                    using (var cmd = new MySqlCommand(query, conn))
                    using (var reader = cmd.ExecuteReader())
                    {

                        while (reader.Read())
                        {
                            int categoryId = reader.GetInt32(0);

                            string categoryName =
                                ReadString(reader, 1).Trim();

                            string positionIds =
                                ReadString(reader, 2);

                            string[] positions = positionIds.Split(
                                new[] { ',' },
                                StringSplitOptions.RemoveEmptyEntries);

                            foreach (string position in positions)
                            {
                                string value = position.Trim();

                                if (string.IsNullOrWhiteSpace(value))
                                    continue;

                                if (!int.TryParse(
                                        value,
                                        NumberStyles.Integer,
                                        CultureInfo.InvariantCulture,
                                        out int positionId))
                                {
                                    throw new InvalidOperationException(
                                        $"Некорректный PositionID: '{value}'. " +
                                        $"Категория: '{categoryName}'.");
                                }

                                // Проверяем принадлежность PositionID
                                // к нескольким категориям

                                if (categoryLookup.TryGetValue(
                                        positionId, out var existing)
                                    && existing.CategoryId != categoryId)
                                {
                                    throw new InvalidOperationException(
                                        $"PositionID = {positionId} " +
                                        $"относится к нескольким категориям. " +
                                        $"Первая: '{existing.CategoryName}'. " +
                                        $"Вторая: '{categoryName}'.");
                                }

                                categoryLookup[positionId] = (
                                    categoryId,
                                    categoryName);
                            }
                        }
                    }
                }

                WriteLog(log,
                    $"Загружено PositionID для категорий: " +
                    $"{categoryLookup.Count}");
                LogExcelStep("Чтение категорий");

                // ============================================================
                // 2.1. Определение собственной категории элемента
                // ============================================================

                (int CategoryId, string CategoryName, bool IsFound)
                    GetOwnCategory(int? positionId)
                {
                    if (positionId.HasValue &&
                        categoryLookup.TryGetValue(
                            positionId.Value, out var category))
                    {
                        return (
                            category.CategoryId,
                            category.CategoryName,
                            true);
                    }

                    return (
                        int.MaxValue,
                        "Без категории",
                        false);
                }

                // Проверяем, что Order состоит ровно из шести цифр

                bool IsValidOrder(string order)
                {
                    return order.Length == 6 &&
                           order.All(c => c >= '0' && c <= '9');
                }

                // ============================================================
                // 2.2. Справочник родительских элементов
                //
                // Ключ: WipCode + Order
                //
                // Загружаем всех потенциальных родителей,
                // даже если они не должны отображаться в Excel.
                // ============================================================

                var parentLookup = new Dictionary<
                    (string WipCode, string Order),
                    HashSet<(
                        int CategoryId,
                        string CategoryName,
                        bool IsFound)>>();

                using (var conn = new MySqlConnection(connStr))
                {
                    conn.Open();

                    string query = @"
            SELECT
                WipCode,
                `Order`,
                PositionID
            FROM testovk.OV11
            WHERE RIGHT(TRIM(`Order`), 2) = '00';";

                    using (var cmd = new MySqlCommand(query, conn))
                    using (var reader = cmd.ExecuteReader())
                    {

                        while (reader.Read())
                        {
                            string wipCode =
                                ReadString(reader, 0).Trim();

                            string order =
                                ReadString(reader, 1).Trim();

                            int? positionId = reader.IsDBNull(2)
                                ? (int?)null
                                : reader.GetInt32(2);

                            if (!IsValidOrder(order))
                                continue;

                            var category = GetOwnCategory(positionId);

                            var key = (wipCode, order);

                            if (!parentLookup.TryGetValue(
                                    key, out var categories))
                            {
                                categories = new HashSet<(
                                    int CategoryId,
                                    string CategoryName,
                                    bool IsFound)>();

                                parentLookup[key] = categories;
                            }

                            categories.Add(category);
                        }
                    }
                }

                WriteLog(log,
                    $"Загружено ключей родительских элементов: " +
                    $"{parentLookup.Count}");
                LogExcelStep("Чтение родительских элементов");

                // ============================================================
                // 2.3. Справочник настроек экспорта позиций
                //
                // PositionID -> (HasSlave, ParentAccount)
                // ============================================================

                var positionSettings = new Dictionary<int, (
                    bool HasSlave,
                    bool ParentAccount)>();

                using (var conn = new MySqlConnection(connStr))
                {
                    conn.Open();

                    string query = @"
            SELECT
                position_id,
                position_hasslave,
                position_parentaccount
            FROM DBEDEQU.Equip_positions_pipes;";

                    using (var cmd = new MySqlCommand(query, conn))
                    using (var reader = cmd.ExecuteReader())
                    {

                        while (reader.Read())
                        {
                            int positionId = reader.GetInt32(0);

                            bool hasSlave =
                                Convert.ToBoolean(reader.GetValue(1));

                            bool parentAccount =
                                Convert.ToBoolean(reader.GetValue(2));

                            positionSettings[positionId] = (
                                hasSlave,
                                parentAccount);
                        }
                    }
                }

                WriteLog(log,
                    $"Загружено настроек позиций: " +
                    $"{positionSettings.Count}");
                LogExcelStep("Чтение настроек позиций");

                // ============================================================
                // 2.4. Проверка необходимости экспорта элемента
                // ============================================================

                bool ShouldExportElement(
                    int? positionId,
                    string order)
                {
                    // Если PositionID отсутствует,
                    // оставляем элемент в спецификации

                    if (!positionId.HasValue)
                        return true;

                    // Комплектации не исключаем на основании
                    // флагов родительских позиций

                    bool isComponent =
                        IsValidOrder(order) &&
                        !order.EndsWith("00");

                    if (isComponent)
                        return true;

                    // Если позиция отсутствует в справочнике,
                    // оставляем её в спецификации

                    if (!positionSettings.TryGetValue(
                            positionId.Value, out var settings))
                    {
                        return true;
                    }

                    // Исключаем родителя только при двух условиях:
                    //
                    // position_hasslave = 1
                    // position_parentaccount = 0

                    return !(settings.HasSlave &&
                             !settings.ParentAccount);
                }

                // ============================================================
                // 3. Получение элементов из OV11
                // ============================================================

                var elements = new List<(
                    int Id,
                    int? PositionId,
                    string SystemName,
                    string Description,
                    string Article,
                    string Manufacturer,
                    string Units,
                    decimal Amount,
                    string Order,
                    string WipCode,
                    string Size)>();

                using (var conn = new MySqlConnection(connStr))
                {
                    conn.Open();

                    string query = @"
            SELECT
                ID,
                PositionID,
                SystemName,
                position_description,
                pipes_article,
                pipes_manufacturer,
                position_units,
                Amount,
                `Order`,
                WipCode,
                Size
            FROM testovk.OV11
            WHERE PositionID NOT IN (
                159, 160, 164, 165, 168, 171
            )
            OR PositionID IS NULL
            ORDER BY ID, RowId;";

                    using (var cmd = new MySqlCommand(query, conn))
                    using (var reader = cmd.ExecuteReader())
                    {

                        while (reader.Read())
                        {
                            int id = reader.GetInt32(0);

                            int? positionId = reader.IsDBNull(1)
                                ? (int?)null
                                : reader.GetInt32(1);

                            string order =
                                ReadString(reader, 8).Trim();

                            string wipCode =
                                ReadString(reader, 9).Trim();

                            string size = ReadString(reader, 10).Trim();

                            // Исключаем из Excel изоляцию с некорректным
                            // размером трубопровода.
                            if (positionId == 208 || positionId == 209)
                            {
                                int slashIndex = size.IndexOf('/');

                                if (slashIndex <= 0)
                                    continue;

                                string pipeDiameter = size.Substring(0, slashIndex).Trim();

                                if (!System.Text.RegularExpressions.Regex.IsMatch(
                                    pipeDiameter, @"\A[0-9]{2,3}\z"))
                                {
                                    continue;
                                }
                            }


                            // ----------------------------------------------------
                            // Проверяем необходимость экспорта элемента
                            //
                            // PositionID = 217 обязательно загружаем,
                            // так как его Amount потребуется для труб.
                            // ----------------------------------------------------

                            if (positionId != bendPositionId &&
                                !ShouldExportElement(positionId, order))
                            {
                                excludedParentsCount++;
                                continue;
                            }

                            // Получаем остальные параметры элемента

                            string systemName =
                                ReadString(reader, 2).Trim();

                            string description =
                                ReadString(reader, 3);

                            string article =
                                ReadString(reader, 4);

                            string manufacturer =
                                ReadString(reader, 5);

                            string units =
                                ReadString(reader, 6);

                            // Amount имеет тип VARCHAR(45).
                            // Преобразуем его в decimal.

                            string amountString = ReadString(reader, 7)
                                .Trim()
                                .Replace(",", ".");

                            if (!decimal.TryParse(
                                    amountString,
                                    NumberStyles.AllowLeadingSign |
                                    NumberStyles.AllowDecimalPoint,
                                    CultureInfo.InvariantCulture,
                                    out decimal amount))
                            {
                                throw new InvalidOperationException(
                                    $"Некорректное значение Amount. " +
                                    $"ID = {id}, " +
                                    $"PositionID = {positionId}, " +
                                    $"Система = {systemName}, " +
                                    $"Amount = '{amountString}'");
                            }

                            elements.Add((
                                id,
                                positionId,
                                systemName,
                                description,
                                article,
                                manufacturer,
                                units,
                                amount,
                                order,
                                wipCode,
                                size));
                        }
                    }
                }

                WriteLog(log,
                    $"Исключено родительских элементов: " +
                    $"{excludedParentsCount}");
                LogExcelStep("Чтение и фильтрация элементов OV11");

                // ============================================================
                // 3.1. Определение итоговой категории элемента
                //
                // Самостоятельный элемент:
                // категория определяется по собственному PositionID.
                //
                // Комплектация:
                // категория наследуется от родительского элемента.
                // ============================================================

                (int CategoryId, string CategoryName, bool IsFound)
                    GetEffectiveCategory(
                        int? positionId,
                        string order,
                        string wipCode)
                {
                    var ownCategory = GetOwnCategory(positionId);

                    if (!IsValidOrder(order))
                        return ownCategory;

                    // Самостоятельный элемент

                    if (order.EndsWith("00"))
                        return ownCategory;

                    // Комплектация:
                    // 120101 -> 120100
                    // 120102 -> 120100

                    string parentOrder =
                        order.Substring(0, 4) + "00";

                    var parentKey = (
                        wipCode,
                        parentOrder);

                    if (parentLookup.TryGetValue(
                            parentKey, out var parentCategories))
                    {
                        // Категория родителя определена однозначно

                        if (parentCategories.Count == 1)
                        {
                            return parentCategories.Single();
                        }

                        // Несколько родителей с разными категориями

                        WriteLog(log,
                            $"Внимание! Неоднозначная категория родителя. " +
                            $"Order = {order}, " +
                            $"ParentOrder = {parentOrder}, " +
                            $"WipCode = {wipCode}");

                        return (
                            int.MaxValue,
                            "Без категории",
                            false);
                    }

                    WriteLog(log,
                        $"Не найден родительский элемент. " +
                        $"Order = {order}, " +
                        $"ParentOrder = {parentOrder}, " +
                        $"WipCode = {wipCode}");

                    // Оставляем собственную категорию элемента

                    return ownCategory;
                }

                // ============================================================
                // 3.2. Перенос Amount изгибов труб к трубам
                //
                // PositionID = 217 -> PositionID = 19
                //
                // Условия соответствия:
                // 1. Одинаковый SystemName.
                // 2. Одинаковое первое число Size (диаметр).
                //
                // PositionID = 217 не записывается в Excel.
                // ============================================================

                // ------------------------------------------------------------
                // 3.2.1. Получение диаметра из Size
                // Используем общий метод GetDiameter:
                // ⌀20x2.8 -> 20; ⌀108x3.8 -> 108; 20 -> 20.
                // ------------------------------------------------------------

                // Формируем ключ сопоставления трубы и изгиба

                (string SystemName, string Diameter) GetPipeKey(
                    string systemName,
                    string size)
                {
                    return (
                        systemName.Trim().ToUpperInvariant(),
                        GetDiameter(size));
                }

                // ------------------------------------------------------------
                // 3.2.2. Справочник труб
                //
                // Ключ: SystemName + Diameter
                // Значение: индексы труб в списке elements
                // ------------------------------------------------------------

                var pipeLookup = new Dictionary<
                    (string SystemName, string Diameter),
                    List<int>>();

                for (int i = 0; i < elements.Count; i++)
                {
                    var element = elements[i];

                    if (element.PositionId != pipePositionId)
                        continue;

                    var key = GetPipeKey(
                        element.SystemName,
                        element.Size);

                    // Пропускаем трубы с некорректным диаметром
                    // или отсутствующим именем системы

                    if (string.IsNullOrWhiteSpace(key.Diameter) ||
                        string.IsNullOrWhiteSpace(key.SystemName))
                    {
                        continue;
                    }

                    if (!pipeLookup.TryGetValue(
                            key, out var indexes))
                    {
                        indexes = new List<int>();

                        pipeLookup[key] = indexes;
                    }

                    indexes.Add(i);
                }

                WriteLog(log,
                    $"Загружено групп труб для переноса Amount: " +
                    $"{pipeLookup.Count}");

                // ------------------------------------------------------------
                // 3.2.3. Суммирование количества изгибов
                //
                // Ключ: SystemName + Diameter
                // Значение: суммарный Amount изгибов
                // ------------------------------------------------------------

                var bendAmountLookup = new Dictionary<
                    (string SystemName, string Diameter),
                    decimal>();

                foreach (var element in elements)
                {
                    if (element.PositionId != bendPositionId)
                        continue;

                    var key = GetPipeKey(
                        element.SystemName,
                        element.Size);

                    // Проверяем корректность исходных данных

                    if (string.IsNullOrWhiteSpace(key.Diameter) ||
                        string.IsNullOrWhiteSpace(key.SystemName))
                    {
                        throw new InvalidOperationException(
                            $"Невозможно определить диаметр " +
                            $"или систему изгиба трубы. " +
                            $"ID = {element.Id}, " +
                            $"Size = '{element.Size}', " +
                            $"SystemName = '{element.SystemName}'");
                    }

                    if (bendAmountLookup.TryGetValue(
                            key, out decimal existingAmount))
                    {
                        bendAmountLookup[key] =
                            existingAmount + element.Amount;
                    }
                    else
                    {
                        bendAmountLookup[key] = element.Amount;
                    }

                    transferredBendsCount++;
                }

                WriteLog(log,
                    $"Сформировано групп изгибов: " +
                    $"{bendAmountLookup.Count}");

                // ------------------------------------------------------------
                // 3.2.4. Перенос количества изгибов к трубам
                // ------------------------------------------------------------

                foreach (var bend in bendAmountLookup)
                {
                    var key = bend.Key;

                    decimal bendAmount = bend.Value;

                    // Ищем соответствующую трубу

                    if (!pipeLookup.TryGetValue(
                            key, out var pipeIndexes))
                    {
                        throw new InvalidOperationException(
                            $"Не найдена труба для изгиба. " +
                            $"PositionID изгиба = {bendPositionId}, " +
                            $"PositionID трубы = {pipePositionId}, " +
                            $"SystemName = {key.SystemName}, " +
                            $"Диаметр = {key.Diameter}, " +
                            $"Amount = {bendAmount}");
                    }

                    // Проверяем, что найденные трубы относятся
                    // к одной итоговой позиции спецификации.
                    //
                    // Это защищает от переноса метража
                    // к произвольной марке или типу трубы.

                    var pipeVariants = pipeIndexes
                        .Select(index =>
                        {
                            var pipe = elements[index];

                            return (
                                pipe.Description,
                                pipe.Article,
                                pipe.Manufacturer,
                                pipe.Units,
                                Category: GetEffectiveCategory(
                                    pipe.PositionId,
                                    pipe.Order,
                                    pipe.WipCode));
                        })
                        .Distinct()
                        .ToList();

                    if (pipeVariants.Count > 1)
                    {
                        throw new InvalidOperationException(
                            $"Найдено несколько различных " +
                            $"вариантов труб для изгиба. " +
                            $"SystemName = {key.SystemName}, " +
                            $"Диаметр = {key.Diameter}. " +
                            $"Невозможно однозначно определить " +
                            $"трубу для переноса Amount.");
                    }

                    // Выбираем только одну трубу.
                    //
                    // Количество изгибов нельзя прибавлять
                    // ко всем трубам, иначе оно будет
                    // многократно продублировано.

                    int targetIndex = pipeIndexes[0];

                    var targetPipe = elements[targetIndex];

                    decimal oldAmount = targetPipe.Amount;

                    // Прибавляем суммарное количество изгибов

                    targetPipe.Amount += bendAmount;

                    // ValueTuple является значимым типом,
                    // поэтому записываем элемент обратно в список

                    elements[targetIndex] = targetPipe;

                    transferredBendsAmount += bendAmount;

                    WriteLog(log,
                        $"Перенос Amount изгибов: " +
                        $"Система = {key.SystemName}, " +
                        $"Диаметр = {key.Diameter}, " +
                        $"{oldAmount} + {bendAmount} = " +
                        $"{targetPipe.Amount}");
                }

                // ------------------------------------------------------------
                // 3.2.5. Исключение изгибов из списка экспорта
                //
                // Исходные данные в MySQL не изменяются.
                // ------------------------------------------------------------

                elements.RemoveAll(
                    x => x.PositionId == bendPositionId);

                WriteLog(log,
                    $"Обработано изгибов труб: " +
                    $"{transferredBendsCount}");

                WriteLog(log,
                    $"Суммарный перенесённый Amount: " +
                    $"{transferredBendsAmount}");

                // ============================================================
                // 4. Назначение группы, подгруппы и категории
                // ============================================================

                var classifiedElements = elements
                    .Select(element => new
                    {
                        Element = element,

                        // Главная группа и подгруппа по SystemName

                        Section = systemLookup.TryGetValue(
                            element.SystemName, out var section)

                            ? section

                            : (
                                Group: "",
                                SubGroup: "",
                                GroupOrder: uint.MaxValue,
                                SubGroupOrder: uint.MaxValue,
                                SubGroupId: int.MaxValue
                            ),

                        // Категория с учетом родительских элементов
                        // и их комплектаций

                        Category = GetEffectiveCategory(
                            element.PositionId,
                            element.Order,
                            element.WipCode)
                    })
                    .ToList();

                LogExcelStep("Перенос изгибов и классификация элементов");

                // ============================================================
                // 5. Вспомогательный метод записи заголовков
                //
                // level = 1 — главная группа
                // level = 2 — подгруппа системы
                // level = 3 — категория
                // ============================================================

                void WriteHeader(string header, int level)
                {
                    var cell = ws.Cell(row, 2);

                    cell.Value = header;

                    cell.Style.Font.Bold = true;
                    cell.Style.Font.Italic = false;

                    cell.Style.Font.Underline =
                        XLFontUnderlineValues.None;

                    cell.Style.Alignment.WrapText = true;

                    cell.Style.Alignment.Horizontal =
                        XLAlignmentHorizontalValues.Left;

                    switch (level)
                    {
                        case 1:

                            // Главный заголовок

                            cell.Style.Font.FontSize = 12;
                            cell.Style.Alignment.Indent = 0;

                            break;

                        case 2:

                            // Подгруппа системы

                            cell.Style.Font.FontSize = 11;
                            cell.Style.Font.Italic = false;
                            cell.Style.Alignment.Indent = 1;

                            break;

                        case 3:

                            // Категория оборудования и материалов

                            cell.Style.Font.FontSize = 11;

                            cell.Style.Font.Underline =
                                XLFontUnderlineValues.Single;

                            cell.Style.Alignment.Indent = 2;

                            break;
                    }

                    // Остальные колонки заголовка оставляем пустыми

                    for (int column = 3; column <= 7; column++)
                    {
                        ws.Cell(row, column).Value = "";
                    }

                    row++;
                }

                // ============================================================
                // 6. Объединение и запись элементов
                // ============================================================

                void WriteElements(IEnumerable<(
                    int Id,
                    int? PositionId,
                    string SystemName,
                    string Description,
                    string Article,
                    string Manufacturer,
                    string Units,
                    decimal Amount,
                    string Order,
                    string WipCode,
                    string Size)> source,
                    bool sortByDescription = false)
                {
                    // Объединение по наименованию и артикулу
                    // внутри текущей категории

                    var groups = source
                        .GroupBy(x => (
                            x.Description,
                            x.Article));

                    // Алфавитная сортировка только внутри категорий
                    var descriptionComparer = StringComparer.Create(
                        CultureInfo.GetCultureInfo("ru-RU"), true);

                    var groupedElements = sortByDescription
                        ? groups.OrderBy(g => g.Key.Description, descriptionComparer)
                                .ThenBy(g => g.Key.Article)
                                .ThenBy(g => g.Min(x => x.Id))
                        : groups.OrderBy(g => g.Min(x => x.Id))
                                .ThenBy(g => g.Key.Description)
                                .ThenBy(g => g.Key.Article);

                    foreach (var group in groupedElements)
                    {
                        string description =
                            group.Key.Description;

                        string article =
                            group.Key.Article;

                        // Суммируем количество элементов

                        decimal totalAmount =
                            group.Sum(x => x.Amount);

                        // Получаем производителей

                        var manufacturers = group
                            .Select(x => x.Manufacturer)
                            .Where(x => !string.IsNullOrWhiteSpace(x))
                            .Distinct()
                            .ToList();

                        // Получаем единицы измерения

                        var unitsList = group
                            .Select(x => x.Units)
                            .Where(x => !string.IsNullOrWhiteSpace(x))
                            .Distinct()
                            .ToList();

                        string manufacturer =
                            manufacturers.FirstOrDefault() ?? "";

                        string units =
                            unitsList.FirstOrDefault() ?? "";

                        // Проверяем различия производителей
                        // и единиц измерения

                        if (manufacturers.Count > 1 ||
                            unitsList.Count > 1)
                        {
                            WriteLog(log,
                                $"Внимание! Различаются производители " +
                                $"или единицы измерения. " +
                                $"Наименование: {description}, " +
                                $"Артикул: {article}");
                        }

                        // Записываем элементы в Excel

                        ws.Cell(row, 2).Value = description;
                        ws.Cell(row, 3).Value = "---";
                        ws.Cell(row, 4).Value = article;
                        ws.Cell(row, 5).Value = manufacturer;
                        ws.Cell(row, 6).Value = units;
                        ws.Cell(row, 7).Value = (double)totalAmount;

                        // Числовой формат без лишней запятой

                        ws.Cell(row, 7).Style.NumberFormat.Format =
                            "General";

                        // Обычное начертание элементов

                        ws.Cell(row, 2).Style.Font.Bold = false;
                        ws.Cell(row, 2).Style.Font.Italic = false;

                        ws.Cell(row, 2).Style.Font.Underline =
                            XLFontUnderlineValues.None;

                        row++;
                        exportedCount++;
                    }
                }

                // ============================================================
                // 7. Формирование главных групп
                // ============================================================

                var mainGroups = classifiedElements

                    .Where(x =>
                        !string.IsNullOrWhiteSpace(x.Section.Group)
                        && !string.IsNullOrWhiteSpace(x.Section.SubGroup))

                    .GroupBy(x => x.Section.Group)

                    .OrderBy(g => g.Min(
                        x => x.Section.GroupOrder))

                    .ThenBy(g => g.Min(
                        x => x.Section.SubGroupId))

                    .ThenBy(g => g.Key);

                // ============================================================
                // 7.1. Преобразование числа в римские цифры
                // ============================================================

                string ToRoman(int number)
                {
                    var romanNumbers = new (int Value, string Symbol)[]
                    {
                (1000, "M"),
                (900,  "CM"),
                (500,  "D"),
                (400,  "CD"),
                (100,  "C"),
                (90,   "XC"),
                (50,   "L"),
                (40,   "XL"),
                (10,   "X"),
                (9,    "IX"),
                (5,    "V"),
                (4,    "IV"),
                (1,    "I")
                    };

                    string result = "";

                    foreach (var item in romanNumbers)
                    {
                        while (number >= item.Value)
                        {
                            result += item.Symbol;
                            number -= item.Value;
                        }
                    }

                    return result;
                }

                // ============================================================
                // 8. Запись трёх уровней заголовков
                // ============================================================

                LogExcelStep("Подготовка группировки");

                int mainGroupNumber = 1;

                foreach (var mainGroup in mainGroups)
                {
                    // --------------------------------------------------------
                    // УРОВЕНЬ 1. Главная группа
                    // Римская нумерация
                    // --------------------------------------------------------

                    WriteHeader(
                        $"{ToRoman(mainGroupNumber)}. {mainGroup.Key}",
                        1);

                    mainGroupNumber++;

                    // Нумерация подгрупп начинается заново
                    // для каждой главной группы

                    int subGroupNumber = 1;

                    var subGroups = mainGroup

                        .GroupBy(x => x.Section.SubGroup)

                        .OrderBy(g => g.Min(
                            x => x.Section.SubGroupOrder))

                        .ThenBy(g => g.Min(
                            x => x.Section.SubGroupId))

                        .ThenBy(g => g.Key);

                    foreach (var subGroup in subGroups)
                    {
                        // ----------------------------------------------------
                        // УРОВЕНЬ 2. Подгруппа системы
                        // Арабская нумерация
                        // ----------------------------------------------------

                        WriteHeader(
                            $"{subGroupNumber}. {subGroup.Key}",
                            2);

                        subGroupNumber++;

                        // Формируем категории внутри подгруппы

                        var categories = subGroup

                            .GroupBy(x => (
                                x.Category.CategoryId,
                                x.Category.CategoryName,
                                x.Category.IsFound))

                            // Ненайденные категории всегда в конце

                            .OrderBy(g => !g.Key.IsFound)

                            // Сортировка по Categories_pipes_parts.id

                            .ThenBy(g => g.Key.CategoryId)

                            .ThenBy(g => g.Key.CategoryName);

                        foreach (var category in categories)
                        {
                            // ------------------------------------------------
                            // УРОВЕНЬ 3. Категория без нумерации
                            // ------------------------------------------------

                            WriteHeader(
                                category.Key.CategoryName,
                                3);

                            // Объединяем и записываем элементы,
                            // включая комплектации родительских семейств

                            WriteElements(
                                category.Select(x => x.Element),
                                sortByDescription: true);
                        }
                    }
                }

                // ============================================================
                // 9. Запись элементов без группы
                // ============================================================

                var ungroupedElements = classifiedElements

                    .Where(x =>
                        string.IsNullOrWhiteSpace(x.Section.Group)
                        || string.IsNullOrWhiteSpace(x.Section.SubGroup))

                    .Select(x => x.Element)

                    .ToList();

                if (ungroupedElements.Count > 0)
                {
                    // Раздел без группы не нумеруется

                    WriteHeader("Без группы", 1);

                    WriteElements(ungroupedElements);

                    WriteLog(log,
                        $"Исходных элементов без группы: " +
                        $"{ungroupedElements.Count}");

                    // Выводим ненайденные имена систем

                    var unknownSystems = ungroupedElements

                        .Select(x =>
                            string.IsNullOrWhiteSpace(x.SystemName)
                                ? "[пустое имя системы]"
                                : x.SystemName)

                        .Distinct()

                        .OrderBy(x => x);

                    foreach (string system in unknownSystems)
                    {
                        WriteLog(log,
                            $"Не найдена группа для системы: {system}");
                    }
                }

                // ============================================================
                // 10. Диагностика элементов без категории
                // ============================================================

                var unknownCategories = classifiedElements

                    .Where(x => !x.Category.IsFound)

                    .ToList();

                WriteLog(log,
                    $"Исходных элементов без категории: " +
                    $"{unknownCategories.Count}");

                var unknownPositionIds = unknownCategories

                    .Select(x => x.Element.PositionId)

                    .Distinct()

                    .OrderBy(x => x);

                foreach (var positionId in unknownPositionIds)
                {
                    WriteLog(log,
                        $"Не определена итоговая категория " +
                        $"для элемента с PositionID: " +
                        $"{positionId?.ToString() ?? "NULL"}");
                }

                // ============================================================
                // 11. Сохранение файла Excel
                // ============================================================

                LogExcelStep($"Группировка, сортировка, запись и стили {row - 2} строк");

                // Настройка переноса текста и высоты строк
                for (int i = 2; i < row; i++)
                {
                    var descriptionCell = ws.Cell(i, 2);

                    // Автоматический перенос текста
                    descriptionCell.Style.Alignment.WrapText = true;

                    // Отключаем уменьшение размера шрифта
                    descriptionCell.Style.Alignment.ShrinkToFit = false;

                    // Вертикальное выравнивание по центру
                    ws.Range(i, 2, i, 7).Style.Alignment.Vertical =
                        XLAlignmentVerticalValues.Center;

                    // Сбрасываем фиксированную высоту строки
                    ws.Row(i).ClearHeight();
                }

                LogExcelStep("Настройка переноса текста и высоты строк");

                workbook.SaveAs(outputPath);
                LogExcelStep("Сохранение workbook.SaveAs");

                // ============================================================
                // 12. Итоговая статистика экспорта
                // ============================================================

                WriteLog(log);
                WriteLog(log, "========================================");
                WriteLog(log, "СТАТИСТИКА ФОРМИРОВАНИЯ СПЕЦИФИКАЦИИ");
                WriteLog(log, "========================================");

                WriteLog(log, $"Создано: {outputPath}");

                WriteLog(log,
                    $"Загружено кодов систем: " +
                    $"{systemLookup.Count}");

                WriteLog(log,
                    $"Загружено категорий PositionID: " +
                    $"{categoryLookup.Count}");

                WriteLog(log,
                    $"Загружено настроек позиций: " +
                    $"{positionSettings.Count}");

                WriteLog(log,
                    $"Исходных элементов после SQL-фильтра: " +
                    $"{elements.Count + excludedParentsCount + transferredBendsCount}");

                WriteLog(log,
                    $"Исключено родительских элементов: " +
                    $"{excludedParentsCount}");

                WriteLog(log,
                    $"Обработано изгибов труб: " +
                    $"{transferredBendsCount}");

                WriteLog(log,
                    $"Перенесено Amount изгибов к трубам: " +
                    $"{transferredBendsAmount}");

                WriteLog(log,
                    $"Исходных элементов для экспорта: " +
                    $"{elements.Count}");

                WriteLog(log,
                    $"Экспортировано объединённых позиций: " +
                    $"{exportedCount}");

                WriteLog(log,
                    $"Количество строк заголовков: " +
                    $"{row - 2 - exportedCount}");

                WriteLog(log,
                    $"Всего строк с заголовками: {row - 2}");

                WriteLog(log, "========================================");

                return outputPath;
            }
        }

        #endregion

        #region 8. Синхронизация с первчиной таблицей OV1
        private static void RefreshOv11(
        MySqlConnection conn,
        MySqlTransaction transaction, Action<string> log = null)
        {
            // ============================================================
            // 1. Добавление и обновление элементов по RowId
            // ============================================================

            const string upsertSql = @"
        INSERT INTO testovk.OV11 (
            RowId,
            FamilyName,
            Ucode,
            PositionID,
            FuncGroup,
            FuncTypes,
            Modification,
            `Order`,
            WorkPressure,
            `Size`,
            SystemName,
            Amount,
            Section,
            Part,
            ID,
            Sorting,
            WipCode,
            `Level`,
            DataHash,
            LastModified,
            LastModifiedBy,
            ProjectName,
            BlockShortCode,
            BlockInternalGuid
        )
        SELECT
            src.RowId,
            src.FamilyName,
            src.Ucode,
            src.PositionID,
            src.FuncGroup,
            src.FuncTypes,
            src.Modification,
            src.`Order`,
            src.WorkPressure,
            src.`Size`,
            src.SystemName,
            src.Amount,
            src.Section,
            src.Part,
            src.ID,
            src.Sorting,
            src.WipCode,
            src.`Level`,
            src.DataHash,
            src.LastModified,
            src.LastModifiedBy,
            src.ProjectName,
            src.BlockShortCode,
            src.BlockInternalGuid
        FROM DBED.OV1 AS src

        ON DUPLICATE KEY UPDATE
            FamilyName        = src.FamilyName,
            Ucode             = src.Ucode,
            PositionID        = src.PositionID,
            FuncGroup         = src.FuncGroup,
            FuncTypes         = src.FuncTypes,
            Modification      = src.Modification,
            `Order`           = src.`Order`,
            WorkPressure      = src.WorkPressure,
            `Size`            = src.`Size`,
            SystemName        = src.SystemName,
            Amount            = src.Amount,
            Section           = src.Section,
            Part              = src.Part,
            ID                = src.ID,
            Sorting           = src.Sorting,
            WipCode           = src.WipCode,
            `Level`           = src.`Level`,
            DataHash          = src.DataHash,
            LastModified      = src.LastModified,
            LastModifiedBy    = src.LastModifiedBy,
            ProjectName       = src.ProjectName,
            BlockShortCode    = src.BlockShortCode,
            BlockInternalGuid = src.BlockInternalGuid;";

            using (var upsertCmd = new MySqlCommand(
                upsertSql, conn, transaction))
            {
                upsertCmd.ExecuteNonQuery();
            }

            // ============================================================
            // 2. Удаление элементов, отсутствующих в OV1
            // ============================================================

            const string deleteSql = @"
        DELETE dst
        FROM testovk.OV11 AS dst
        LEFT JOIN DBED.OV1 AS src
            ON src.RowId = dst.RowId
        WHERE src.RowId IS NULL;";

            using (var deleteCmd = new MySqlCommand(
                deleteSql, conn, transaction))
            {
                int deleted = deleteCmd.ExecuteNonQuery();

                WriteLog(log,
                    $"Удалено неактуальных элементов: {deleted}");
            }

            WriteLog(log,
                "Синхронизация OV1 и OV11 завершена.");
        }
        #endregion
    }

    // Передаёт сообщения из Excel AppDomain в существующий лог ViewModel.
    public sealed class ExcelDomainLogger : MarshalByRefObject
    {
        private readonly Action<string> _log;

        public ExcelDomainLogger(Action<string> log)
        {
            _log = log;
        }

        public void Write(string message)
        {
            if (_log != null)
                _log(message);
            else
                Console.WriteLine(message);
        }

        public override object InitializeLifetimeService()
        {
            return null;
        }
    }

    // Создаётся в отдельном AppDomain; объекты Revit через границу не передаются.
    public sealed class ExcelDomainWorker : MarshalByRefObject
    {
        public string Run(
            string modelName,
            string connectionString,
            ExcelDomainLogger logger,
            string outputDirectory)
        {
            logger.Write($"XslxMaker выполняется в AppDomain: {AppDomain.CurrentDomain.FriendlyName}");
            return Solver.XslxMaker(
                modelName,
                logger.Write,
                connectionString,
                outputDirectory);
        }

        public override object InitializeLifetimeService()
        {
            return null;
        }
    }

    public class AdressBrendListElements
    {
        public int? id { get; set; }
        public int? GUID { get; set; }
        public string pipes_manufacturer { get; set; }
        public string pipes_article { get; set; }
        public int? pipes_position_id { get; set; }
        public string pipes_size { get; set; }
        public string pipes_modification { get; set; }
        public string pipes_workpressure { get; set; }
        public int copy_index { get; set; } //убрали пока 
    }
}
