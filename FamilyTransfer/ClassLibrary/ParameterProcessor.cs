using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using FamilyTransfer;
using FamilyTransfer.Cache;
using FamilyTransfer.Caching;
using RevitToMySQL.Caching;
using System;
using System.Collections.Generic;
using System.Linq;
using VentilationEquipmentParser;
using MySql.Data.MySqlClient;
using System.Reflection;


//привести в соответсвие типов данных параметров Size...
namespace RevitToMySQL
{
    public static class ParameterProcessor
    {
        public static List<FamilyInfo> GetParameters(
            List<Element> elements,
            Document mainDoc,
            DatabaseCache dbCache,
            SectionCache sectionCache,
            Dictionary<Document, ITypeParameterCacheProvider> typeCaches,
            string wipCode,
            BlockResolver blockResolver,
            string blockShortCode)
        {
            if (elements == null || !elements.Any())
                return new List<FamilyInfo>();

            var result = new List<FamilyInfo>(elements.Count);

            //временное решение, перенести загрузку словаря в кэш
            var dictionaryPosId = GetPositionsUcode("DBEDEQU");

            //временное решение, перенести определение уровня в отдельный класс
            var levelsByDocument = elements
                .Select(e => e.Document)
                .Distinct()
                .ToDictionary(
                    doc => doc,
                    doc => new FilteredElementCollector(doc)
                        .OfClass(typeof(Level))
                        .Cast<Level>()
                        .OrderByDescending(level => level.ProjectElevation)
                        .ToArray());

            foreach (var e in elements)
            {
                Document elementDoc = e.Document;

                if (!typeCaches.TryGetValue(elementDoc, out var typeCache))//если не получается получить данные из переданного словаря с кэшэм, создай новый

                {
                    typeCache = new TypeParameterCacheProvider(elementDoc);
                    typeCaches[elementDoc] = typeCache;
                }


                //создание кэша параметров и кэша типов
                var instanceCache = new ParameterCache(e);//кэш экземпляра
                var typeCacheForElement = typeCache.Get(e);//кэш типа конкретного экземпляра
                var resolver = new ParameterResolver(instanceCache, typeCacheForElement);//объединение экземляра + типа

                //получение всех параметров 
                string familyName = GetFamilyName(e, resolver);
                string ucode = GetUcode(e, resolver);
                int posId = dictionaryPosId.TryGetValue(ucode, out var v) ? v : 0; // новый параметр
                string funcGroup = GetFuncGroup(resolver);
                string funcType = GetFuncType(resolver);
                string modification = GetModification(resolver);
                string workPressure = GetWorkPressure(e, resolver);
                string ductEI = GetDuctEI(resolver);
                string systemName = GetSystemName(e, resolver);

                //string size = GetElementSize(e, resolver); вернуть вариант с резолвером

                //решение по размеру с костылем для pos 73 \|/
                string size = GetElementSize(e, posId);
                //string size = GetElementSize(e);
                
                string amount = GetElementAmount(e, resolver);
                //string Level = DensityAnalyzer.GetOverallBoundingBox(e);
                var sectionInfo = sectionCache.GetSectionAndPartForElement(e);
                int sortingCode = GetSortingCode(e, systemName, dbCache);
                string order = MakeOrder(funcGroup, funcType, dbCache);
                string projectName = GetProjectName(e.Document, mainDoc);

                var item = new FamilyInfo
                {
                    FamilyName = familyName,
                    Ucode = ucode,
                    PositionID = posId,
                    FuncGroup = funcGroup,
                    FuncTypes = funcType,
                    Modification = modification,
                    WorkPressure = workPressure,
                    DuctEI = ductEI,
                    Order = order,
                    Size = size,
                    SystemName = systemName,
                    Amount = amount,
                    Section = sectionInfo.section ?? "-",
                    Part = sectionInfo.part ?? "-",
                    ID = e.Id.IntegerValue,
                    SortingCode = sortingCode,
                    WipCode = wipCode,
                    ProjectName = projectName,
                    Level = GetLowerLevelName(e, levelsByDocument[elementDoc]),
                    BlockShortCode = blockShortCode,
                    BlockInternalGuid = blockResolver.GetBlockInternalGuid(blockShortCode)
                };
                HashHelper.UpdateHash(item);
                result.Add(item);
            }
            return result;
        }

        //временное решение
        private static readonly double LevelTolerance = UnitUtils.ConvertToInternalUnits(0.01, DisplayUnitType.DUT_MILLIMETERS);
        private static string GetLowerLevelName(Element element, Level[] levelsDescending)
        {
            var bounds = element.get_BoundingBox(null);
            if (bounds == null)
                return "0";

            double bottomZ = bounds.Min.Z;
            var level = levelsDescending.FirstOrDefault(
                candidate => candidate.ProjectElevation <= bottomZ + LevelTolerance);

            return level?.Name ?? "0";
        }

        //временное решение, перенести загрузку словаря в кэш
        public static Dictionary<string, int> GetPositionsUcode(string DB)
        {
            string connstring = ConnectionStringHelper.GetConnectionStringFromSecretJson(DB);
            var result = new Dictionary<string, int>();

            string query = @"SELECT position_ucode, position_id
             FROM DBEDEQU.Equip_positions_pipes
             WHERE position_ucode IS NOT NULL
               AND position_id IS NOT NULL";

            using (MySqlConnection conn = new MySqlConnection(connstring))
            {
                conn.Open();
                using (MySqlCommand cmd = new MySqlCommand(query, conn))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        string ucode = reader.IsDBNull(0) ? "" : reader.GetValue(0).ToString();
                        int pos_id = reader.GetInt32(1);
                        result[ucode] = pos_id;
                    }
                }
            }
            return result;
        }
        private static string GetProjectName(Document elementDoc, Document mainDoc)
        {
            try
            {
                if (elementDoc == null)
                    return mainDoc?.Title ?? "-";
                if (elementDoc.IsLinked)
                {
                    string title = elementDoc.Title;
                    if (title.Contains("\\"))
                        title = System.IO.Path.GetFileName(title);
                    if (title.Contains("/"))
                        title = System.IO.Path.GetFileName(title);
                    return title ?? "-";
                }
                return mainDoc?.Title ?? elementDoc.Title ?? "-";
            }
            catch
            {
                return "-";
            }
        }
        private static string GetFamilyName(Element element, ParameterResolver resolver)
        {
            string value = resolver.GetString(ParametersInfo.FamilyName);
            if (!string.IsNullOrEmpty(value))
                return value;

            Parameter param = element.get_Parameter(BuiltInParameter.ELEM_FAMILY_PARAM);
            if (param != null && param.HasValue)
                return param.AsValueString() ?? "Не указано";

            return "Не указано";
        }
        private static string GetUcode(Element element, ParameterResolver resolver)
        {
            if (element is Pipe)
            {
                Parameter segmentParam = element.get_Parameter(BuiltInParameter.RBS_PIPE_CLASS_PARAM);
                if (segmentParam != null && segmentParam.HasValue)
                {
                    string segmentValue = segmentParam.AsValueString();
                    if (!string.IsNullOrEmpty(segmentValue))
                    {
                        string[] parts = segmentValue.Split('/');
                        if (parts.Length > 0 && !string.IsNullOrEmpty(parts[parts.Length - 1]))
                            return parts[parts.Length - 1];
                    }
                }
            }
            string ucode = resolver.GetString(ParametersInfo.UCode);
            return !string.IsNullOrEmpty(ucode) ? ucode : "-";
        }
        private static string GetFuncGroup(ParameterResolver resolver)
        {
            string value = resolver.GetString(ParametersInfo.FuncGroup);
            return !string.IsNullOrEmpty(value) ? value : "-";
        }
        private static string GetFuncType(ParameterResolver resolver)
        {
            string value = resolver.GetString(ParametersInfo.FuncType);
            return !string.IsNullOrEmpty(value) ? value : "-";
        }
        private static string GetModification(ParameterResolver resolver)
        {
            string value = resolver.GetString(ParametersInfo.Modification);
            if (string.IsNullOrEmpty(value))
                return "-";            
            if (value.Length >= 2 && value.StartsWith("[") && value.EndsWith("]"))
            {
                value = value.Substring(1, value.Length - 2);
            }
            return value;

            //    string value = resolver.GetString(ParametersInfo.Modification);
            //    return !string.IsNullOrEmpty(value) ? value : "-";

        }       
        private static string GetWorkPressure(Element element, ParameterResolver resolver)
        {
            //обработка изоляции трубопроводов с учетом указания "нет" в давлении
            if (element is PipeInsulation)
            {
                string value1 = resolver.GetString(ParametersInfo.WorkPressureNominal);
                return !string.IsNullOrEmpty(value1) ? value1 : "нет";
            }
            string value = resolver.GetString(ParametersInfo.WorkPressureNominal);
            return !string.IsNullOrEmpty(value) ? value : "-";
        }
        private static string GetDuctEI(ParameterResolver resolver)
        {
            string value = resolver.GetString(ParametersInfo.FireResistance);
            return !string.IsNullOrEmpty(value) ? value : "-";
        }
        private static string GetSystemName(Element element, ParameterResolver resolver)
        {
            Parameter param = element.get_Parameter(BuiltInParameter.RBS_DUCT_PIPE_SYSTEM_ABBREVIATION_PARAM);
            if (param != null && param.HasValue)
            {
                string value = param.AsString()?.Trim();
                if (!string.IsNullOrEmpty(value))
                {
                    string[] parts = value.Split('.', ',');
                    if (parts.Length > 0)
                        return parts[0].Trim();
                }
            }
            string mepSystem = resolver.GetString(ParametersInfo.SystemNameMEP);
            if (!string.IsNullOrEmpty(mepSystem))
            {
                string[] parts = mepSystem.Split('.', ',');
                if (parts.Length > 0)
                    return parts[0].Trim();
            }
            return "-";
        }
        //временное решение по вычислению размеров
        private static string GetElementSize(Element e, int posId)
        {
            if (e == null) return "-";
            try
            {
                if (e is Pipe)
                {
                    // Получаем параметры наружного и внутреннего диаметров
                    Parameter outerParam = e.LookupParameter(ParametersInfo.OuterDiameter);
                    Parameter innerParam = e.LookupParameter(ParametersInfo.InnerDiameter);

                    // Проверяем наличие параметров, их тип и наличие значений
                    if (outerParam == null ||
                        innerParam == null ||
                        outerParam.StorageType != StorageType.Double ||
                        innerParam.StorageType != StorageType.Double ||
                        !outerParam.HasValue ||
                        !innerParam.HasValue)
                    {
                        return "-";
                    }

                    // Переводим диаметры из футов в миллиметры
                    double outerDiam = UnitUtils.ConvertFromInternalUnits(
                        outerParam.AsDouble(), DisplayUnitType.DUT_MILLIMETERS);

                    double innerDiam = UnitUtils.ConvertFromInternalUnits(
                        innerParam.AsDouble(), DisplayUnitType.DUT_MILLIMETERS);

                    // Проверяем корректность диаметров
                    if (double.IsNaN(outerDiam) ||
                        double.IsNaN(innerDiam) ||
                        double.IsInfinity(outerDiam) ||
                        double.IsInfinity(innerDiam) ||
                        innerDiam <= 0 ||
                        outerDiam <= innerDiam)
                    {
                        return "-";
                    }

                    // Рассчитываем толщину стенки
                    double wallThickness = (outerDiam - innerDiam) / 2;

                    // Округляем значения до двух знаков после запятой
                    outerDiam = Math.Round(outerDiam, 2);
                    wallThickness = Math.Round(wallThickness, 2);

                    if (wallThickness <= 0)
                        return "-";

                    // Если наружный диаметр больше 60 мм
                    if (outerDiam > 60)
                    {
                        return FormattableString.Invariant(
                            $"\u2300{outerDiam:0.##}x{wallThickness:0.##}");
                    }

                    // Получаем расчётный размер трубы
                    Parameter sizeParam = e.get_Parameter(
                        BuiltInParameter.RBS_CALCULATED_SIZE);

                    if (sizeParam == null ||
                        sizeParam.StorageType != StorageType.String ||
                        !sizeParam.HasValue)
                    {
                        return "-";
                    }

                    string size = sizeParam.AsString();

                    if (string.IsNullOrWhiteSpace(size))
                        return "-";

                    // Если наружный диаметр меньше или равен 60 мм
                    return FormattableString.Invariant(
                        $"\u2300{size.Trim()}x{wallThickness:0.##}");
                }
                if (e is Duct)
                {
                    //круглые
                    Parameter diameterParam = e.get_Parameter(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM);
                    if (diameterParam != null && diameterParam.HasValue && diameterParam.AsDouble() > 0)
                    {
                        return diameterParam.AsValueString() ?? "-";
                    }

                    //прямоугольные
                    Parameter heightParam = e.get_Parameter(BuiltInParameter.RBS_CURVE_HEIGHT_PARAM);
                    Parameter widthParam = e.get_Parameter(BuiltInParameter.RBS_CURVE_WIDTH_PARAM);
                    if (heightParam != null && widthParam != null &&
                        heightParam.HasValue && widthParam.HasValue)
                    {
                        double heightInMM = UnitUtils.ConvertFromInternalUnits(heightParam.AsDouble(), DisplayUnitType.DUT_MILLIMETERS);
                        double widthInMM = UnitUtils.ConvertFromInternalUnits(widthParam.AsDouble(), DisplayUnitType.DUT_MILLIMETERS);
                        return $"{Math.Max(heightInMM, widthInMM)}x{Math.Min(heightInMM, widthInMM)}";
                    }
                    return "-";
                }
                if (e.Category.Id.IntegerValue == (int)BuiltInCategory.OST_DuctAccessory)
                {
                    Parameter widthParam = e.LookupParameter("MEP_Ширина 1");
                    Parameter heightParam = e.LookupParameter("MEP_Высота 1");

                    if (widthParam != null && heightParam != null)
                    {
                        double width = widthParam.AsDouble() is double widthInFeet
                            ? UnitUtils.ConvertFromInternalUnits(widthInFeet, DisplayUnitType.DUT_MILLIMETERS)
                            : 0;

                        double height = heightParam.AsDouble() is double heightInFeet
                            ? UnitUtils.ConvertFromInternalUnits(heightInFeet, DisplayUnitType.DUT_MILLIMETERS)
                            : 0;

                        return $"{Math.Max(width, height)}x{Math.Min(width, height)}";
                    }
                    Parameter diamParam = e.LookupParameter("MEP_Диаметр 1");
                    if (diamParam != null)
                    {
                        double diam = diamParam.AsDouble() is double diamInFeet
                            ? UnitUtils.ConvertFromInternalUnits(diamInFeet, DisplayUnitType.DUT_MILLIMETERS)
                            : 0;

                        return $"{diam}";
                    }
                    return "-";
                }
                if (e.Category.Id.IntegerValue == (int)BuiltInCategory.OST_DuctTerminal)
                {
                    double widthNom = e.LookupParameter("MEP_Ширина_Номинальная")?.AsDouble() is double widthNomInFeet
                        ? UnitUtils.ConvertFromInternalUnits(widthNomInFeet, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;

                    double heightNom = e.LookupParameter("MEP_Высота_Номинальная")?.AsDouble() is double heightNomInFeet
                        ? UnitUtils.ConvertFromInternalUnits(heightNomInFeet, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;

                    if (!double.IsNaN(widthNom) && !double.IsNaN(heightNom))
                    {
                        return $"{Math.Max(widthNom, heightNom):F0}x{Math.Min(widthNom, heightNom):F0}";
                    }

                    double width = e.LookupParameter("MEP_Ширина 1")?.AsDouble() is double widthInFeet
                        ? UnitUtils.ConvertFromInternalUnits(widthInFeet, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;

                    double height = e.LookupParameter("MEP_Высота 1")?.AsDouble() is double heightInFeet
                        ? UnitUtils.ConvertFromInternalUnits(heightInFeet, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;

                    if (!double.IsNaN(width) && !double.IsNaN(height))
                    {
                        return $"{Math.Max(width, height):F0}x{Math.Min(width, height):F0}";
                    }

                    double diam = e.LookupParameter("MEP_Диаметр 1")?.AsDouble() is double diamInFeet
                        ? UnitUtils.ConvertFromInternalUnits(diamInFeet, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;

                    if (!double.IsNaN(diam))
                    {
                        return $"{diam}";
                    }
                    return "-";
                }
                if (e.Category.Id.IntegerValue == (int)BuiltInCategory.OST_PipeAccessory)
                {
                    //костыльное решения для posID 73
                    if (posId == 73)
                    {
                        double diam3 = e.LookupParameter(ParametersInfo.Diameter3)?.AsDouble() is double diamInFeet3
                        ? UnitUtils.ConvertFromInternalUnits(diamInFeet3, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;
                        if (!double.IsNaN(diam3))
                        {
                            return $"{diam3:F0}";
                        }
                    }
                    double diam = e.LookupParameter(ParametersInfo.Diameter1)?.AsDouble() is double diamInFeet
                        ? UnitUtils.ConvertFromInternalUnits(diamInFeet, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;
                    if (!double.IsNaN(diam))
                    {
                        return $"{diam:F0}";
                    }

                    //рассмотреть код ниже, при ненадобности - удалить 
                    double pipeSize = e.get_Parameter(BuiltInParameter.RBS_PIPE_SIZE_MAXIMUM)?.AsDouble() is double sizeInFeet
                        ? UnitUtils.ConvertFromInternalUnits(sizeInFeet, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;
                    if (!double.IsNaN(pipeSize))
                    {
                        return $"{pipeSize:F0}";
                    }
                    return "-";
                }
                if (e.Category.Id.IntegerValue == (int)BuiltInCategory.OST_PipeFitting)
                {
                    double maxSize = e.LookupParameter("Максимальный диаметр")?.AsDouble() is double maxInFeet
                        ? UnitUtils.ConvertFromInternalUnits(maxInFeet, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;

                    double minSize = e.LookupParameter("Минимальный диаметр")?.AsDouble() is double minInFeet
                        ? UnitUtils.ConvertFromInternalUnits(minInFeet, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;

                    if (!double.IsNaN(maxSize) && !double.IsNaN(minSize))
                    {
                        //return $"{Math.Max(maxSize, minSize)} - {Math.Min(maxSize, minSize)}";
                        return $"{Math.Max(maxSize, minSize)}";
                    }
                    //НО появись тройники с разными диамтрами в стволе и проходе!!!
                    double diamLeft = e.LookupParameter("Диаметр_слева")?.AsDouble() is double diamLeftFeet
                       ? UnitUtils.ConvertFromInternalUnits(diamLeftFeet, DisplayUnitType.DUT_MILLIMETERS)
                       : double.NaN;

                    double diamRight = e.LookupParameter("Диаметр_справа")?.AsDouble() is double diamRightFeet
                      ? UnitUtils.ConvertFromInternalUnits(diamRightFeet, DisplayUnitType.DUT_MILLIMETERS)
                      : double.NaN;

                    if (!double.IsNaN(diamLeft) && !double.IsNaN(diamRight) && diamLeft == diamRight)
                    {
                        return $"{diamLeft}";
                    }
                    double diam2 = e.LookupParameter("MEP_Диаметр 2")?.AsDouble() is double diam2InFeet
                        ? UnitUtils.ConvertFromInternalUnits(diam2InFeet, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;

                    if (!double.IsNaN(diam2))
                    {
                        return $"{diam2}";
                    }

                    return "-";
                }
                if (e is FamilyInstance)
                {
                    //Parameter param = e.get_Parameter(BuiltInParameter.RBS_CALCULATED_SIZE);
                    Parameter param = e.LookupParameter(ParametersInfo.Diameter1);
                    return param?.AsString() ?? "-";
                }
                if (e is PipeInsulation)
                {
                    //определение размера трубы на котором изоляция
                    Parameter pipesizeParam = e.get_Parameter(BuiltInParameter.RBS_PIPE_CALCULATED_SIZE);
                    string pipesize = pipesizeParam != null && pipesizeParam.StorageType == StorageType.String
                                      && !string.IsNullOrEmpty(pipesizeParam.AsString())
                                          ? pipesizeParam.AsString()
                                          : "-";

                    //определение толшины изоляции
                    double thicknessInMm = e.get_Parameter(BuiltInParameter.RBS_INSULATION_THICKNESS_FOR_PIPE)?.AsDouble() is double thickness
                        ? UnitUtils.ConvertFromInternalUnits(thickness, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;

                    return !double.IsNaN(thicknessInMm) ? $"{pipesize}/{thicknessInMm}" : "-";
                }
                if (e is DuctInsulation)
                {
                    double thicknessInMm = e.get_Parameter(BuiltInParameter.RBS_INSULATION_THICKNESS_FOR_DUCT)?.AsDouble() is double thickness
                        ? UnitUtils.ConvertFromInternalUnits(thickness, DisplayUnitType.DUT_MILLIMETERS)
                        : double.NaN;

                    return !double.IsNaN(thicknessInMm) ? $"{thicknessInMm}" : "-";
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Ошибка получения размера: {ex.Message}");
            }
            return "-";
        }
        //private static string GetElementSize(Element e, ParameterResolver resolver)
        //{
        //    if (e == null) return "-";
        //    try
        //    {
        //        if (e is Pipe)
        //        {
        //            var sizeParam = e.get_Parameter(BuiltInParameter.RBS_CALCULATED_SIZE);
        //            string size = sizeParam?.AsString() ?? "-";

        //            double? outerDiam = resolver.GetDouble(ParametersInfo.OuterDiameter);
        //            double? innerDiam = resolver.GetDouble(ParametersInfo.InnerDiameter);

        //            if (outerDiam.HasValue && innerDiam.HasValue)
        //            {
        //                double outerMm = UnitUtils.ConvertFromInternalUnits(outerDiam.Value, DisplayUnitType.DUT_MILLIMETERS);
        //                double innerMm = UnitUtils.ConvertFromInternalUnits(innerDiam.Value, DisplayUnitType.DUT_MILLIMETERS);
        //                double wallThickness = (outerMm - innerMm) / 2;
        //                return $"{size}x{wallThickness:F1}";
        //            }
        //            return size;
        //        }
        //        if (e is Duct)
        //        {
        //            //круглые
        //            Parameter diameterParam = e.get_Parameter(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM);
        //            if (diameterParam != null && diameterParam.HasValue && diameterParam.AsDouble() > 0)
        //                return diameterParam.AsValueString() ?? "-";

        //            //прямоугольные заменить на решение через резолвер 
        //            Parameter heightParam = e.get_Parameter(BuiltInParameter.RBS_CURVE_HEIGHT_PARAM);
        //            Parameter widthParam = e.get_Parameter(BuiltInParameter.RBS_CURVE_WIDTH_PARAM);
        //            if (heightParam != null && widthParam != null &&
        //                heightParam.HasValue && widthParam.HasValue)
        //            {
        //                double heightInMM = UnitUtils.ConvertFromInternalUnits(heightParam.AsDouble(), DisplayUnitType.DUT_MILLIMETERS);
        //                double widthInMM = UnitUtils.ConvertFromInternalUnits(widthParam.AsDouble(), DisplayUnitType.DUT_MILLIMETERS);
        //                return $"{Math.Max(heightInMM, widthInMM)}x{Math.Min(heightInMM, widthInMM)}";
        //            }
        //            return "-";
        //        }
        //        if (e.Category?.Id.IntegerValue == (int)BuiltInCategory.OST_DuctAccessory)
        //        {
        //            double? width = resolver.GetDouble(ParametersInfo.WidthMep);
        //            double? height = resolver.GetDouble(ParametersInfo.HeightMep);
        //            if (width.HasValue && height.HasValue)
        //            {
        //                double widthMm = UnitUtils.ConvertFromInternalUnits(width.Value, DisplayUnitType.DUT_MILLIMETERS);
        //                double heightMm = UnitUtils.ConvertFromInternalUnits(height.Value, DisplayUnitType.DUT_MILLIMETERS);
        //                return $"{Math.Max(widthMm, heightMm):F0}x{Math.Min(widthMm, heightMm):F0}";
        //            }
        //            double? diam = resolver.GetDouble(ParametersInfo.Diameter1);
        //            if (diam.HasValue)
        //            { 
        //                double diamMm = UnitUtils.ConvertFromInternalUnits(diam.Value, DisplayUnitType.DUT_MILLIMETERS);
        //                return $"{diamMm:F0}";
        //            }
        //            return "-";
        //        }
        //    }
        //    catch (Exception ex)
        //    {
        //        System.Diagnostics.Debug.WriteLine($" Ошибка получения размера: {ex.Message}");
        //    }
        //    return "-";
        //} 
        private static string GetElementAmount(Element e, ParameterResolver resolver)
        {
            if (e == null) return "-";
            try
            {
                if (e is Pipe || e is Duct)
                {
                    Parameter lengthParam = e.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH);
                    if (lengthParam != null && lengthParam.HasValue && Math.Abs(lengthParam.AsDouble()) > 1e-6)
                    {
                        double lengthInMeters = UnitUtils.ConvertFromInternalUnits(lengthParam.AsDouble(), DisplayUnitType.DUT_METERS);
                        return lengthInMeters.ToString("F2");
                    }
                    return "-";
                }
                //убрать костыль, сделать правильный подсчет изоляции на отводах \|/ 
                if (e is PipeInsulation)
                {
                    Parameter length = e.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH);
                    if (length != null && length.HasValue && Math.Abs(length.AsDouble()) > 1e-6)
                    {
                        double lengthInMeters = UnitUtils.ConvertFromInternalUnits(length.AsDouble(), DisplayUnitType.DUT_METERS);
                        return lengthInMeters.ToString("F2");
                    }
                    return "0";
                }
                if (e is DuctInsulation)
                {
                    Parameter areaParam = e.get_Parameter(BuiltInParameter.RBS_CURVE_SURFACE_AREA);
                    if (areaParam != null && areaParam.HasValue && Math.Abs(areaParam.AsDouble()) > 1e-6)
                    {
                        double areaInSquareMeters = UnitUtils.ConvertFromInternalUnits(areaParam.AsDouble(), DisplayUnitType.DUT_SQUARE_METERS);
                        return areaInSquareMeters.ToString("F2");
                    }
                    return "-";
                }
                //убрать костыль, сделать более гибко и универсально для Изгибов \|/
                if (e.Category?.Id.IntegerValue == (int)BuiltInCategory.OST_PipeFitting)
                {
                    Parameter lengthParam = e.LookupParameter(ParametersInfo.Length);
                    if (lengthParam == null || 
                        lengthParam.StorageType != StorageType.Double
                        || !lengthParam.HasValue)
                        return "1";

                    double lengthInMeters = UnitUtils.ConvertFromInternalUnits(lengthParam.AsDouble(), DisplayUnitType.DUT_METERS);
                    return lengthInMeters.ToString("F2");
                }
                return "1";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Ошибка получения количества: {ex.Message}");
                return "-";
            }
        }
        private static string MakeOrder(string funcGroup, string funcType, DatabaseCache dbCache)
        {
            if (dbCache == null) return "-";
            string order = "-";
            try
            {
                int? groupOrder = dbCache.GetFuncGroupOrder(funcGroup ?? "");
                int? typeOrder = dbCache.GetFuncTypeOrder(funcType ?? "");

                string groupOrderStr = groupOrder.HasValue ? groupOrder.Value.ToString("D2") : "00";
                string typeOrderStr = typeOrder.HasValue ? typeOrder.Value.ToString("D2") : "00";

                return $"{groupOrderStr}{typeOrderStr}00";
            }
            catch
            {
                return "-";
            }
        }
        private static int GetSortingCode(Element element, string systemName, DatabaseCache dbCache)
        {
            if (element == null || dbCache == null) return 0;
            try
            {
                Parameter ductParam = element.get_Parameter(BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM);
                string sysDuctName = ductParam?.AsValueString() ?? "";

                if (!string.IsNullOrEmpty(sysDuctName) && IsDuctSystem(sysDuctName))
                {
                    string processedName = SystemTransformer(sysDuctName);
                    int? code = dbCache.GetSortingCodeOV2(processedName);
                    if (code.HasValue)
                        return code.Value;
                }
                if (!string.IsNullOrEmpty(systemName) && (systemName.Contains("Т") || systemName.Contains("T")))
                {
                    int? code = dbCache.GetSortingCodeOV1(systemName);
                    if (code.HasValue)
                        return code.Value;
                }
            }
            catch
            {
                return 0;
            }
            return 0;
        }
        private static bool IsDuctSystem(string systemName)
        {
            if (string.IsNullOrEmpty(systemName)) return false;
            return systemName.Contains("П") || systemName.Contains("В") ||
                   systemName.Contains("ДП") || systemName.Contains("ДВ") ||
                   systemName.Contains("ПЕ") || systemName.Contains("ВЕ") || systemName.Contains("ДПЕ");
        }
        private static string SystemTransformer(string origSystem)
        {
            if (string.IsNullOrEmpty(origSystem)) return origSystem ?? "";
            string[] parts = origSystem.Split('.');
            if (parts.Length >= 2)
            {
                string firstPart = parts[0] ?? "";
                if (origSystem.EndsWith("а") || origSystem.EndsWith("a"))
                    return firstPart + "а";
                return firstPart;
            }
            return origSystem;
        }
    }
}