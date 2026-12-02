using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using FamilyTransfer;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using static RevitToMySQL.DatabaseCache;
using System.Globalization;

namespace RevitToMySQL
{
    public class EquipmentDetector
    {
        public static List<FamilyInfo> Equip(
            List<Element> familyList,
            Document doc,
            DatabaseCache dbCache,
            SectionCache sectionCache,
            Dictionary<string, FamilyInfo> parentsData,
            string wipCode,
            Action<string> log = null)
        {
            if (familyList == null ||
                !familyList.Any() ||
                dbCache == null ||
                parentsData == null)
            {
                return new List<FamilyInfo>();
            }

            var result = new List<FamilyInfo>();
            int parentsMissing = 0;
            int keysMissing = 0;
            int parentsMatched = 0;
            int candidates = 0;
            int triggersRejected = 0;
            int duplicates = 0;

            var missingExamples = new HashSet<string>();
            var triggerExamples = new HashSet<string>();

            log?.Invoke("EquipmentDetector: диагностика отбора включена");

            var uniqueKeys = new HashSet<string>(
                StringComparer.Ordinal);

            try
            {
                foreach (Element element in familyList)
                {
                    if (element == null)
                        continue;
                    Element familyType = null;
                    ElementId typeId = element.GetTypeId();

                    if (typeId != null && typeId != ElementId.InvalidElementId)
                    {
                        familyType = element.Document.GetElement(typeId);
                    }

                    string parentKey = $"{element.Document.GetHashCode()}_" + $"{element.Id.IntegerValue}";

                    if (!parentsData.TryGetValue(parentKey, out FamilyInfo parentInfo))
                    {
                        parentsMissing++;
                        continue;
                    }

                    int sorting = parentInfo.SortingCode;

                    string systemName = parentInfo.SystemName ?? "-";

                    string section = parentInfo.Section ?? "-";

                    string part = parentInfo.Part ?? "-";

                    string ucode = parentInfo.Ucode?.Trim() ?? "-";

                    string modification = parentInfo.Modification?.Trim() ?? "-";

                    List<SubEquipment> subEquipment = dbCache.GetSubEquipment(ucode, modification);

                    if (subEquipment == null || subEquipment.Count == 0)
                    {
                        keysMissing++;

                        if (missingExamples.Count < 5)
                        {
                            missingExamples.Add(
                                $"ID={element.Id.IntegerValue}, " +
                                $"код=[{ucode}], модификация=[{modification}]");
                        }

                        continue;
                    }

                    parentsMatched++;

                    string familySize = ExtractSize(familyType);

                    int equipmentIndex = 0;

                    foreach (SubEquipment sub in subEquipment)
                    {
                        if (sub == null)
                            continue;

                        candidates++;

                        if (!ShouldInclude(element, familyType, sub, log))
                        {
                            triggersRejected++;

                            if (triggerExamples.Count < 5)
                            {
                                triggerExamples.Add(
                                    $"ID={element.Id.IntegerValue}, " +
                                    $"код родителя=[{ucode}], " +
                                    $"триггер=[{sub.TriggerInstruction}]");
                            }

                            continue;
                        }
                        equipmentIndex++;

                        string orderSub = sub.EquipOrder;

                        string order = MakeOrder(parentInfo.Order, orderSub);

                        int equipmentId = CreateEquipmentId(
                                parentId: element.Id.IntegerValue,
                                parentWipCode: wipCode,
                                ucode: sub.Ucode,
                                modification: sub.Modification,
                                equipOrder: sub.EquipOrder,
                                index: equipmentIndex);

                        var equipItem = new FamilyInfo
                        {
                            FamilyName = "комплектация",
                            Ucode = sub.Ucode ?? "",
                            PositionID = dbCache.GetPositionId(sub.Ucode),
                            
                            Modification = sub.Modification ?? "",
                            WorkPressure = sub.WorkPressure ?? "",
                            Size = GetFinalSize(sub.Size, familySize),
                            Amount = sub.Amount ?? "-",
                            SystemName = systemName,
                            //ID = equipmentId,
                            ID = parentInfo.ID,
                            Section = section,
                            Part = part,
                            Order = order,
                            SortingCode = sorting,
                            WipCode = wipCode,
                            ProjectName = parentInfo.ProjectName,
                            Level = "0",
                            BlockShortCode = parentInfo.BlockShortCode,
                            BlockInternalGuid = parentInfo.BlockInternalGuid
                        };

                        HashHelper.UpdateHash(equipItem);

                        string uniqueKey = $"{equipItem.ID}|{equipItem.WipCode}";
                        if (!uniqueKeys.Add(uniqueKey))
                        {
                            duplicates++;
                            System.Diagnostics.Debug.WriteLine(
                                "Обнаружен дубликат комплектации: " +
                                $"ID={equipItem.ID}, " +
                                $"WipCode={equipItem.WipCode}, " +
                                $"Ucode={equipItem.Ucode}, " +
                                $"Modification={equipItem.Modification}");
                            continue;
                        }

                        result.Add(equipItem);
                    }
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show(
                    "Ошибка",
                    $"Ошибка в EquipmentDetector:\n\n{ex.Message}\n\n" +
                    $"StackTrace:\n{ex.StackTrace}");
            }
            log?.Invoke(                        $"Комплектации — проверено элементов: {familyList.Count}; " +
                        $"нет родителя: {parentsMissing}; " +
                        $"нет пары в справочнике: {keysMissing}; " +
                        $"родителей с совпадением: {parentsMatched}; " +
                        $"кандидатов: {candidates}; " +
                        $"отклонено триггером: {triggersRejected}; " +
                        $"дубликатов: {duplicates}; " +
                        $"создано: {result.Count}");

            foreach (string example in missingExamples)
            {
                log?.Invoke("Нет совпадения: " + example);
            }

            foreach (string example in triggerExamples)
            {
                log?.Invoke("Отклонено триггером: " + example);
            }

            return result;
        }

        private static int CreateEquipmentId(
            int parentId,
            string parentWipCode,
            string ucode,
            string modification,
            string equipOrder,
            int index)
        {
            string source =
                $"{parentId}|" +
                $"{parentWipCode ?? ""}|" +
                $"{ucode ?? ""}|" +
                $"{modification ?? ""}|" +
                $"{equipOrder ?? ""}|" +
                $"{index}";

            using (SHA256 sha256 = SHA256.Create())
            {
                byte[] bytes = Encoding.UTF8.GetBytes(source);
                byte[] hash = sha256.ComputeHash(bytes);
                int hashValue = BitConverter.ToInt32(hash, 0);
                if (hashValue == int.MinValue)
                {
                    hashValue = int.MaxValue;
                }
                int equipmentId = -Math.Abs(hashValue);
                if (equipmentId == 0)
                {
                    equipmentId = -1;
                }
                return equipmentId;
            }
        }
        private static bool ShouldInclude(Element element, Element familyType, SubEquipment sub, Action<string> log = null)
        {
            if (sub == null)
                return false;

            string instruction = sub.TriggerInstruction?.Trim();

            if (string.IsNullOrWhiteSpace(instruction) ||
                instruction.Equals("нет", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            try
            {
                Match match = Regex.Match(
                    instruction,
                    @"^param\{\s*(bool|num)\s*:\s*([^:{}]+)\s*:\s*([^{}]+)\s*\}$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

                if (!match.Success)
                {
                    if (instruction.StartsWith(
                            "param", StringComparison.OrdinalIgnoreCase))
                    {
                        log?.Invoke("Неподдерживаемый триггер: " + instruction);
                        return false;
                    }

                    Parameter legacyParameter =
                        GetParameter(element, familyType, instruction);

                    string legacyValue =
                        GetParameterValue(legacyParameter)?.Trim();

                    if (string.IsNullOrWhiteSpace(legacyValue))
                        return false;

                    if (TryReadTriggerBool(legacyValue, out bool legacyBool))
                        return legacyBool;

                    return true;
                }

                string kind = match.Groups[1].Value.Trim();
                string parameterName = match.Groups[2].Value.Trim();
                string expectedText = match.Groups[3].Value.Trim();

                Parameter parameter = GetParameter(element, familyType, parameterName);

                if (parameter == null || !parameter.HasValue)
                {
                    parameter = familyType?.LookupParameter(parameterName);
                }

                if (parameter == null || !parameter.HasValue)
                {
                    log?.Invoke(
                        $"Триггер: параметр [{parameterName}] " +
                        $"не найден или не заполнен. ID={element.Id.IntegerValue}");

                    return false;
                }

                if (kind.Equals("bool", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryReadTriggerBool(expectedText, out bool expectedBool))
                    {
                        log?.Invoke(
                            "Некорректное логическое значение: " + instruction);

                        return false;
                    }

                    bool actualBool;

                    if (parameter.StorageType == StorageType.Integer)
                    {
                        int actual = parameter.AsInteger();

                        if (actual != 0 && actual != 1)
                            return false;

                        actualBool = actual == 1;
                    }
                    else if (!TryReadTriggerBool(
                                 GetParameterValue(parameter), out actualBool))
                    {
                        log?.Invoke(
                            $"Не удалось прочитать флажок [{parameterName}]. " +
                            $"ID={element.Id.IntegerValue}");

                        return false;
                    }

                    return actualBool == expectedBool;
                }

                if (!double.TryParse(
                        expectedText.Replace(',', '.'),
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out double expectedMm) ||
                    double.IsNaN(expectedMm) ||
                    double.IsInfinity(expectedMm))
                {
                    log?.Invoke("Некорректное число в триггере: " + instruction);
                    return false;
                }

                if (parameter.StorageType != StorageType.Double)
                {
                    log?.Invoke(
                        $"Ожидался параметр длины [{parameterName}]. " +
                        $"ID={element.Id.IntegerValue}");

                    return false;
                }

                double actualMm = UnitUtils.ConvertFromInternalUnits(parameter.AsDouble(), DisplayUnitType.DUT_MILLIMETERS);

                return Math.Abs(actualMm - expectedMm) <= 0.001;
            }
            catch (Exception ex)
            {
                log?.Invoke(
                    $"Ошибка проверки триггера [{instruction}], " +
                    $"ID={element.Id.IntegerValue}: {ex.Message}");

                return false;
            }
        }
        private static bool TryReadTriggerBool(string text, out bool value)
        {
            value = false;

            switch ((text ?? "").Trim().ToLowerInvariant())
            {
                case "1":
                case "true":
                case "да":
                case "yes":
                    value = true;
                    return true;

                case "0":
                case "false":
                case "нет":
                case "no":
                    value = false;
                    return true;

                default:
                    return false;
            }
        }
        private static Parameter GetParameter(Element element, Element familyType, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(parameterName))
                return null;
            try
            {
                Parameter parameter = element?.LookupParameter(parameterName);

                if (parameter != null)
                {
                    return parameter;
                }
            }
            catch
            {
            }

            try
            {
                Parameter parameter = familyType?.LookupParameter(parameterName);
                if (parameter != null)
                {
                    return parameter;
                }
            }
            catch
            {
            }
            return null;
        }
        private static string GetParameterValue(Parameter parameter)
        {
            if (parameter == null || !parameter.HasValue)
            {
                return null;
            }
            try
            {
                switch (parameter.StorageType)
                {
                    case StorageType.String:

                        return parameter.AsString();

                    case StorageType.Integer:

                        return parameter
                            .AsInteger()
                            .ToString();

                    case StorageType.Double:

                        string valueString =
                            parameter.AsValueString();

                        if (!string.IsNullOrWhiteSpace(valueString))
                        {
                            return valueString;
                        }

                        return parameter
                            .AsDouble()
                            .ToString(System.Globalization.CultureInfo.InvariantCulture);

                    case StorageType.ElementId:

                        return parameter
                            .AsElementId()
                            .IntegerValue.ToString();

                    default:

                        return parameter.AsValueString();
                }
            }
            catch
            {
                return null;
            }
        }
        private static string MakeOrder(string parentOrder, string equipOrder)
        {
            if (string.IsNullOrEmpty(parentOrder) || parentOrder.Length < 4)
            {
                return "-";
            }
            if (string.IsNullOrEmpty(equipOrder))
            {
                return "-";
            }
            equipOrder = equipOrder.Trim();

            if (equipOrder.All(char.IsDigit))
            {
                string orderNum =
                    equipOrder.PadLeft(2, '0');

                return parentOrder.Substring(0, 4) +
                       orderNum;
            }
            return "-";
        }
        public static string ExtractSize(Element familyType)
        {
            if (familyType == null)
                return "-";
            try
            {
                string sizeDirty = familyType
                        .LookupParameter(ParametersInfo.Diameter1)?
                        .AsValueString()?
                        .Trim()
                    ?? "-";
                if (!string.IsNullOrWhiteSpace(sizeDirty) &&
                    sizeDirty != "-")
                {
                    return CleanSize(sizeDirty);
                }
                string[] parameterNames =
                {
                    ParametersInfo.Diameter1,
                    "Диаметр",
                    "Диаметр условный",
                    "Размер",
                    "Ширина",
                    "Высота"
                };
                foreach (string parameterName in parameterNames)
                {
                    Parameter parameter =
                        familyType.LookupParameter(parameterName);

                    if (parameter == null ||
                        !parameter.HasValue)
                    {
                        continue;
                    }
                    string value = parameter.AsValueString() ?? parameter.AsString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return CleanSize(value.Trim());
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Ошибка ExtractSize: {ex.Message}");
            }
            return "-";
        }
        private static string GetFinalSize(string equipmentSize, string familySize)
        {
            if (string.IsNullOrWhiteSpace(equipmentSize))
            {
                return CleanSize(familySize);
            }
            equipmentSize = equipmentSize.Trim();
            if (equipmentSize.Equals("asparent", StringComparison.OrdinalIgnoreCase))
            {
                return CleanSize(familySize);
            }
            if (equipmentSize == "{SIZE}" ||
                equipmentSize == "[SIZE]" ||
                equipmentSize == "$SIZE$" ||
                equipmentSize.Equals("SIZE", StringComparison.OrdinalIgnoreCase))
            {
                return CleanSize(familySize);
            }
            if (equipmentSize == "-")
            {
                return "-";
            }
            string result = equipmentSize;
            result = result.Replace("{SIZE}", familySize ?? "-");
            result = result.Replace("[SIZE]", familySize ?? "-");
            result = result.Replace("$SIZE$", familySize ?? "-");
            return CleanSize(result);
        }
        private static string CleanSize(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "-";

            string result = value.Trim();
            result = Regex.Replace(result, @"\s*(мм|см|м|mm|cm|m)\s*$", "", RegexOptions.IgnoreCase);
            result = Regex.Replace(result, @"[^\d\.,xхX]", "");
            result = result.Replace(',', '.');
            result = result.Replace("х", "x").Replace("Х", "x").Replace("X", "x");
            result = Regex.Replace(result, @"\.+", ".");
            result = result.TrimEnd('.');
            result = Regex.Replace(result, @"x+", "x");
            result = result.Trim('x');
            if (string.IsNullOrWhiteSpace(result))
                return "-";

            return result;
        }
    }
}