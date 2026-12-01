using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitToMySQL;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
/*
namespace FamilyTransfer.ClassLibrary
{
    internal class FindingLevels
    {
        private Document doc;
        private Dictionary<string, Level> _levels;

        public class LevelElements
        {
            public string Name { get; set; }
            public string Max { get; set; }
            public string Min { get; set; }

        }

        public class LevelBoundingBox
        {
            public string Name { get; set; }
            public XYZ min { get; set; }
            public XYZ max { get; set; }

        }

        // получаем уровни из КФ
        public Dictionary<int, Level> CollectAllLevels(Document doc)
        {
            return new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .OrderBy(x => x.Elevation)
                .Select((level, index) => new { level, index })
                .ToDictionary(x => x.index + 1, x => x.level);
        }
        // получаем все формы 
        public List<Element> CollectAllMass(Document doc)
        {
            return new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Mass)
                 .WhereElementIsNotElementType()
                 .ToList();
        }
        //создаем клетки
        public Dictionary<int, LevelBoundingBox> CreateShells(string name, XYZ coordinates)
        {
            Dictionary<int, Level> alllevels = CollectAllLevels(doc);
            List<Element> elements = CollectAllMass(doc);

            XYZ minn = 
            LevelBoundingBox


        }
 




        // --- ПОЛУЧИЛИ ВСЕ УРОВНИ ИЗ КФ/ИЗ СВЯЗАННОЙ МОДЕЛИ --- //

        // --- ПОЛУЧИЛИ ВСЕ ФОРМЫ ИЗ КФ/ИЗ СВЯЗАННОЙ МОДЕЛИ --- //

        // --- СОЗДАЛИ КЛЕТКИ ОГРАНИЧЕННЫЕ ФОРМОЙ КФ И УРОВНЯМИ --- //

        // --- ПРОВЕРИЛИ ОТНОСИТСЯ ЛИ ЭЛЕМЕНТ(БОЛЬШАЯ ЧАСТЬ) К КЛЕТКЕ
        // - считываем клетки с низу, если в клетке боле 100элементов. считаем каждый пока не дойдем до относительно пустого, это будут подвал(нет) 1,2 этаж(бкт)
        // - считываем клетки вверх до первой попавшейся
        // 


    }





}
*/