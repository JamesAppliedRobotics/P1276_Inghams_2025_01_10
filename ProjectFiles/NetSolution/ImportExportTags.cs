#region Using directives

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FTOptix.CommunicationDriver;
using FTOptix.Core;
using FTOptix.HMIProject;
using FTOptix.NetLogic;
using UAManagedCore;
using FTOptix.Alarm;
using FTOptix.Recipe;
using FTOptix.SQLiteStore;
using FTOptix.Store;
using FTOptix.EventLogger;
using FTOptix.DataLogger;

#endregion

public class ImportExportTags : BaseNetLogic
{
    [ExportMethod]
    public void ExportToCsv()
    {
        exportTagsTask?.Dispose();
        exportTagsTask = new LongRunningTask(ExportTagsMethod, LogicObject);
        exportTagsTask.Start();
    }

    [ExportMethod]
    public void ImportOrUpdateFromCsv()
    {
        importTagsTask?.Dispose();
        importTagsTask = new LongRunningTask(ImportTagsMethod, LogicObject);
        importTagsTask.Start();
    }

    private void ImportTagsMethod()
    {
        var startingNode = InformationModel.Get(LogicObject.GetVariable("StartingNode").Value);
        try
        {
            var utilsTags = new PlcUtilities(LogicObject, startingNode);
            Log.Info(MethodBase.GetCurrentMethod().Name, $"Importing tags to {Log.Node(startingNode)}");
            utilsTags.ImportOrUpdateFromCsv();
        }
        catch (Exception ex)
        {
            Log.Error(MethodBase.GetCurrentMethod().Name, $"Cannot complete the import process, error: {ex.Message}");
        }
    }

    private void ExportTagsMethod()
    {
        var startingNode = InformationModel.Get(LogicObject.GetVariable("StartingNode").Value);
        try
        {
            var utilsTags = new PlcUtilities(LogicObject, startingNode);
            Log.Info(MethodBase.GetCurrentMethod().Name, $"Exporting tags from {Log.Node(startingNode)}");
            utilsTags.ExportToCsv();
        }
        catch (Exception ex)
        {
            Log.Error(MethodBase.GetCurrentMethod().Name, $"Cannot complete the export process, error: {ex.Message}");
        }
    }

    private LongRunningTask importTagsTask;
    private LongRunningTask exportTagsTask;
}

internal class PlcUtilities
{
    public PlcUtilities(IUAObject logicObject, IUANode startingNode)
    {
        // Check CSV file path
        var csvPathVariable = logicObject.GetVariable("CsvPath");
        csvFilePath = new ResourceUri(csvPathVariable.Value).Uri;
        if (string.IsNullOrEmpty(csvFilePath))
            throw new ArgumentException("CSV file path must be non-empty");

        ValidationResultCode resultCode = ValidateStationAndCommunicationDriver(startingNode, out var driverType);
        // Check whether all nodes are instances and not types and if we are exporting PLC tags and not other variables
        if (resultCode != ValidationResultCode.Success)
        {
            switch (resultCode)
            {
                case ValidationResultCode.NothingFound:
                    throw new ArgumentException("StartingNode is not a descendant of a CommDriver, only PLC tags can be imported/exported");
                case ValidationResultCode.FoundCommStationType:
                    throw new ArgumentException("StartingNode is a descendant of a Station type, only instances are allowed for import/export");
                case ValidationResultCode.FoundCommDriverType:
                    throw new ArgumentException("StartingNode is a descendant of a Communication Driver type, only instances are allowed for import/export");
            }
        }

        driverTypeName = InformationModel.Get<CommunicationDriver>(driverType).GetType().FullName.Replace(".Driver", "");

        // Check if we are exporting a children of the Tags folder (no Types or other stuff)
        if (!IsChildOfTagsFolder(startingNode))
        {
            throw new ArgumentException("StartingNode is not a descendant of a CommDriver Tags folder, only PLC tags can be imported/exported");
        }
        SetManageSubFolderValue(logicObject);
        this.startingNode = startingNode;
    }

    public void ExportToCsv() => WriteTagsToCsv(startingNode);

    public void ImportOrUpdateFromCsv()
    {
        try
        {
            using var reader = new StreamReader(csvFilePath);
            var line = reader.ReadLine();
            var header = line.Split(CsvSeparator);
            while ((line = reader.ReadLine()) != null)
            {
                var values = line.Split(CsvSeparator);
                CreateOrUpdateTagFromCsvLine(values, header);
            }
            Log.Info(MethodBase.GetCurrentMethod().Name, $"Tags updated: {tagsUpdated}");
            Log.Info(MethodBase.GetCurrentMethod().Name, $"Tags created: {tagsCreated}");
            Log.Info(MethodBase.GetCurrentMethod().Name, $"Tag structures created: {tagStructuresCreated}");
            if (manageSubFolders)
                Log.Info(MethodBase.GetCurrentMethod().Name, $"Folder created: {foldersCreated}");
        }
        catch (Exception ex)
        {
            Log.Error(MethodBase.GetCurrentMethod().Name, ex.Message);
        }
    }

    #region private methods

    private static void SetManageSubFolderValue(IUAObject logicObject)
    {
        manageSubFolders = logicObject.GetVariable("ManageSubFolders").Value;
    }

    private static bool IsChildOfTagsFolder(IUANode startingNode)
    {
        return startingNode.BrowseName == "Tags" || (startingNode.NodeId != Project.Current.NodeId && IsChildOfTagsFolder(startingNode.Owner));
    }

    private static NodeId GetDriverType(IUANode startingNode)
    {
        if (startingNode is FTOptix.CommunicationDriver.CommunicationDriver)
            return startingNode.NodeId;
        else if (startingNode.NodeId == Project.Current.NodeId)
            return NodeId.Empty;
        else
            return GetDriverType(startingNode.Owner);
    }

    private static ValidationResultCode ValidateStationAndCommunicationDriver(IUANode startingNode, out NodeId communicationDriverNode)
    {
        if (startingNode.NodeId == Project.Current.NodeId)
        {
            communicationDriverNode = NodeId.Empty;
            return ValidationResultCode.NothingFound;
        }
        else
        {
            switch (startingNode)
            {
                case FTOptix.CommunicationDriver.CommunicationStation:
                    return ValidateStationAndCommunicationDriver(startingNode.Owner, out communicationDriverNode);
                case FTOptix.CommunicationDriver.CommunicationDriver:
                    communicationDriverNode = startingNode.NodeId;
                    return ValidationResultCode.Success;
                case FTOptix.CommunicationDriver.CommunicationStationType:
                    communicationDriverNode = NodeId.Empty;
                    return ValidationResultCode.FoundCommStationType;
                case FTOptix.CommunicationDriver.CommunicationDriverType:
                    communicationDriverNode = NodeId.Empty;
                    return ValidationResultCode.FoundCommDriverType;
                default:
                    return ValidateStationAndCommunicationDriver(startingNode.Owner, out communicationDriverNode);
            }
        }
    }

    private void CreateOrUpdateTagFromCsvLine(string[] values, string[] header)
    {
        try
        {
            var tagTypeString = values[GetElementIndex(header, customTagsPropertiesNames[0])];
            if (tagTypeString == typeof(FTOptix.CommunicationDriver.TagStructure).FullName)
            {
                var rawArrayDimensions = GetArrayLengthString(values, header);
                var arrayDimensions = new List<uint>();
                if (rawArrayDimensions != string.Empty)
                {
                    if (rawArrayDimensions.Contains('|'))
                    {
                        foreach (var rawArrayDimension in rawArrayDimensions.Split('|'))
                        {
                            arrayDimensions.Add(uint.Parse(rawArrayDimension));
                        }
                    }
                    else
                    {
                        arrayDimensions.Add(uint.Parse(rawArrayDimensions));
                    }
                }
                var tagStructure = InformationModel.MakeVariable<TagStructure>(GetBrowseName(values, header), UAManagedCore.OpcUa.DataTypes.Structure, arrayDimensions.ToArray());
                GenerateTagStructure(values, header, tagStructure);
            }
            else if (tagTypeString == typeof(FTOptix.Core.Folder).FullName && manageSubFolders)
            {
                Folder newFolder = InformationModel.MakeObject<Folder>(GetBrowseName(values, header));
                GenerateFolder(values, header, newFolder);
            }
            else
            {
                GenerateTag(values, header, tagTypeString);
            }
        }
        catch (Exception ex)
        {
            Log.Error(MethodBase.GetCurrentMethod().Name, ex.Message);
        }
    }

    private void GenerateTagStructure(string[] values, string[] header, UAVariable tagStructure)
    {
        var tagBrowsePath = GetBrowsePath(values, header);
        var owner = GetOwnerNode(startingNode, tagBrowsePath, true);
        var alreadyExistingNode = GetAlreadyExistingNode(owner, tagStructure) != null;

        if (!alreadyExistingNode)
        {
            owner.Add(tagStructure);
            tagStructuresCreated++;
        }
    }

    private void GenerateTag(string[] values, string[] header, string tagTypeString)
    {
        // Check if the imported tag is compatible with the current driver
        if (driverTypeName != tagTypeString.Replace(".Tag", ""))
        {
            if (tagTypeString != typeof(FTOptix.Core.Folder).FullName)
            {
                Log.Warning(MethodBase.GetCurrentMethod().Name, $"Tag type \"{tagTypeString}\" is incompatible with \"{driverTypeName}\", make sure to select the proper StartingNode");
            }
            return;
        }
        // Proceed with creation
        try
        {
            FTOptix.CommunicationDriver.Tag tag;
            var tagBrowseName = GetBrowseName(values, header);
            var tagBrowsePath = GetBrowsePath(values, header);
            var tagDataTypeString = GetDataTypeString(values, header);
            var tagArrayLengthString = GetArrayLengthString(values, header);

            if (tagsTypeMapping.ContainsKey(tagTypeString))
            {
                Type targetType = tagsTypeMapping.GetValueOrDefault(tagTypeString);
                QualifiedName newTagQualifiedName = new QualifiedName(tagBrowseName);
                MethodInfo makeMethod = typeof(InformationModel).GetMethod("Make").MakeGenericMethod(targetType);
                tag = (FTOptix.CommunicationDriver.Tag) makeMethod.Invoke(null, new object[] { newTagQualifiedName });
            }
            else
            {
                Log.Warning(MethodBase.GetCurrentMethod().Name, $"Tag type \"{tagTypeString}\" is not supported by this script, element will be skipped");
                return;
            }

            tag.DataType = GetOpcUaDataType(tagDataTypeString);
            if (tagArrayLengthString != string.Empty)
                SetTagArrayDimensions(tag, tagArrayLengthString);

            foreach (var property in GetTypePropertyInfos(tag.GetType()))
            {
                if (!property.CanWrite)
                    continue;

                var propertyCsvIndex = GetElementIndex(header, property.Name);
                if (propertyCsvIndex == -1)
                    continue;

                var value = values[propertyCsvIndex];
                if (string.IsNullOrEmpty(value))
                    continue;

                if (property.PropertyType.IsEnum)
                {
                    if (property.PropertyType.Name == "ValueRank")
                        continue;

                    var enumValue = Enum.Parse(property.PropertyType, value);
                    SetPropertyValue(tag, property, enumValue);
                }
                else
                {
                    switch (Type.GetTypeCode(property.PropertyType))
                    {
                        case TypeCode.Int16:
                            SetPropertyValue(tag, property.Name, short.Parse(value));
                            break;

                        case TypeCode.Int32:
                            SetPropertyValue(tag, property.Name, int.Parse(value));
                            break;

                        case TypeCode.UInt16:
                            SetPropertyValue(tag, property.Name, ushort.Parse(value));
                            break;

                        case TypeCode.UInt32:
                            SetPropertyValue(tag, property.Name, uint.Parse(value));
                            break;

                        case TypeCode.Double:
                            SetPropertyValue(tag, property.Name, double.Parse(value));
                            break;

                        case TypeCode.Byte:
                            SetPropertyValue(tag, property.Name, byte.Parse(value));
                            break;

                        case TypeCode.Boolean:
                            SetPropertyValue(tag, property.Name, bool.Parse(value));
                            break;

                        case TypeCode.String:
                            SetPropertyValue(tag, property.Name, value);
                            break;

                        default:
                            Log.Warning(MethodBase.GetCurrentMethod().Name, $"Unsopported type ({property.PropertyType.FullName}) for property {property.Name}");
                            break;
                    }
                }
            }

            var owner = GetOwnerNode(startingNode, tagBrowsePath, true);
            var alreadyExistingTag = GetAlreadyExistingNode(owner, tag);

            if (alreadyExistingTag != null)
            {
                TagsUpdate(alreadyExistingTag, tag);
                tagsUpdated++;
            }
            else
            {
                owner.Add(tag);
                tagsCreated++;
            }
        }
        catch (Exception ex)
        {
            Log.Error(MethodBase.GetCurrentMethod().Name, ex.Message);
        }
    }

    private void GenerateFolder(string[] values, string[] header, UAObject newFolder)
    {
        string tagBrowsePath = GetBrowsePath(values, header);
        IUANode owner = GetOwnerNode(startingNode, tagBrowsePath, true);
        bool alreadyExistingNode = GetAlreadyExistingNode(owner, newFolder) != null;

        if (!alreadyExistingNode)
        {
            owner.Add(newFolder);
            foldersCreated++;
        }
    }

    private static void SetTagArrayDimensions(FTOptix.CommunicationDriver.Tag tag, string tagArrayLengthString)
    {
        var isDataMatrix = tagArrayLengthString.Contains(ArrayLengthSeparator);
        if (isDataMatrix)
        {
            var indexes = tagArrayLengthString.Split(ArrayLengthSeparator);
            var index0 = uint.Parse(indexes[0]);
            var index1 = uint.Parse(indexes[1]);
            tag.ArrayDimensions = new uint[] { index0, index1 };
        }
        else
        {
            var index = uint.Parse(tagArrayLengthString);
            tag.ArrayDimensions = new uint[] { index };
        }
    }

    private static void TagsUpdate(IUANode destinationTag, FTOptix.CommunicationDriver.Tag sourceTag)
    {
        try
        {
            var destinationValueType = ((UAManagedCore.UAVariable) destinationTag).Value.Value.GetType();
            var sourceValueType = sourceTag.Value.Value.GetType();
            if (destinationValueType != sourceValueType)
            {
                Log.Error(MethodBase.GetCurrentMethod().Name, $"Tag {destinationTag.BrowseName} cannot be updated because its type is \"{destinationValueType}\" while the imported data is declared as \"{sourceValueType}\"");
                return;
            }

            var tagProperties = GetPropertiesNamesFromTagType(sourceTag.GetType());
            foreach (var property in tagProperties)
            {
                var value = GetPropertyValue(sourceTag, property);
                if (value == null)
                    continue;

                SetPropertyValue(destinationTag, property, value);
            }
        }
        catch (Exception ex)
        {
            Log.Error(MethodBase.GetCurrentMethod().Name, $"Error while updating tag \"{destinationTag.BrowseName}\", error: {ex.StackTrace} {ex.Message}");
        }
    }

    private static IUANode GetAlreadyExistingNode(IUANode tagOwner, IUANode tag) => tagOwner?.Children.FirstOrDefault(t => t.BrowseName == tag.BrowseName);

    private IUANode GetOwnerNode(IUANode startingNode, string relativePath, bool generateOwner)
    {
        // set the owner with starting node
        var tagOwner = startingNode;

        // if starting node is null, return null
        if (tagOwner == null)
            return null;

        // split the path string to retrieve an array with all owners of the node
        var pathElements = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Jump the first owner (the ancestral is linked to NetLogic) and check if all owners exists
        for (var i = 1; i < pathElements.Length - 1; i++)
        {
            // If the owner not exist and the flag generate is true, create a new TagStructure and add to current tagOwner
            if (tagOwner.Get(pathElements[i]) == null && generateOwner)
            {
                tagOwner.Add(InformationModel.MakeVariable<TagStructure>(pathElements[i], UAManagedCore.OpcUa.DataTypes.Structure));
                tagStructuresCreated++;
            }

            // Retrieve the sub owner by get function of actual owner
            tagOwner = tagOwner?.Get(pathElements[i]);
        }
        // return the near owner of the node
        return tagOwner;
    }

    private static int GetElementIndex(string[] array, string key) => Array.IndexOf(array, key);

    private void WriteTagsToCsv(IUANode startingNode)
    {
        try
        {
            File.Create(csvFilePath).Close();
            var firstTag = GetOneOfTheTags(startingNode);
            var csvHeader = GenerateCsvHeader(firstTag);
            var tagPropertiesNames = GetTagPropertiesNames(firstTag);
            var tagsAndStructures = new ElementsToExport();
            GetTagsAndStructures(startingNode, ref tagsAndStructures);
            var tags = tagsAndStructures.TagsList;
            var tagsStructures = tagsAndStructures.StructuresList.Where(t => t.ArrayDimensions.Length == 0);
            var tagsStructureArrays = tagsAndStructures.StructuresList.Where(t => t.ArrayDimensions.Length != 0);
            var folders = tagsAndStructures.FoldersList;

            var encoding = System.Text.Encoding.Unicode;

            using (var streamWriter = new StreamWriter(csvFilePath, false, encoding))
            {
                streamWriter.WriteLine(csvHeader);
                if (manageSubFolders)
                {
                    foreach (var folder in folders)
                        WriteTagOnCsv<FTOptix.Core.Folder>(folder, tagPropertiesNames, streamWriter);
                }
                foreach (var tagStructure in tagsStructures)
                    WriteTagOnCsv<FTOptix.CommunicationDriver.TagStructure>(tagStructure, tagPropertiesNames, streamWriter);
                foreach (var tagStructureArray in tagsStructureArrays)
                    WriteTagOnCsv<FTOptix.CommunicationDriver.TagStructure>(tagStructureArray, tagPropertiesNames, streamWriter);
                foreach (var tag in tags)
                    WriteTagOnCsv<FTOptix.CommunicationDriver.Tag>(tag, tagPropertiesNames, streamWriter);
            }

            Log.Info(MethodBase.GetCurrentMethod().Name, $"Tags exported: {tags.Count}");
            Log.Info(MethodBase.GetCurrentMethod().Name, $"Tag structures exported: {tagsStructures.Count()}");
            Log.Info(MethodBase.GetCurrentMethod().Name, $"Tag structure arrays exported: {tagsStructureArrays.Count()}");
            if (manageSubFolders)
            {
                Log.Info(MethodBase.GetCurrentMethod().Name, $"Folder exported: {folders.Count}");
            }
        }
        catch (Exception ex)
        {
            Log.Error(MethodBase.GetCurrentMethod().Name, $"Error while exporting tags to CSV: {ex.Message}");
        }
    }

    private void WriteTagOnCsv<T>(T type, List<string> tagPropertiesNames, StreamWriter sWriter)
    {
        var tRow = GetPropertyInfoFromTag<T>(type, tagPropertiesNames);
        sWriter.WriteLine(string.Join(CsvSeparator, tRow));
    }

    private IUANode GetOneOfTheTags(IUANode startingNode)
    {
        if (startingNode is FTOptix.CommunicationDriver.Tag)
            return startingNode;

        if (startingNode.Children.Count > 0)
        {
            return startingNode.Children.First().GetType().Name == nameof(FTOptix.CommunicationDriver.Tag) ? startingNode.Children.First() : GetOneOfTheTags(startingNode.Children.First());
        }

        return null;
    }

    private static HashSet<string> GetPropertiesNamesFromTagType(Type type)
    {
        var propertiesNames = new HashSet<string>();
        foreach (var p in GetTypePropertyInfos(type))
        {
            if (p.PropertyType.Name != typeof(IUAVariable).Name)
                _ = propertiesNames.Add(p.Name);
        }

        return propertiesNames;
    }

    private static PropertyInfo[] GetTypePropertyInfos(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

    private static List<string> GetTagPropertiesNames(IUANode node)
    {
        var tagProperties = GetPropertiesNamesFromTagType(node.GetType());
        return ComposeCustomAndNativeTagPropertiesNames(tagProperties);
    }

    private static List<string> ComposeCustomAndNativeTagPropertiesNames(HashSet<string> tagProperties)
    {
        List<string> tagsPropertiesNames = new();
        tagsPropertiesNames.AddRange(customTagsPropertiesNames);
        tagsPropertiesNames.AddRange(tagProperties);
        return tagsPropertiesNames;
    }

    private static string GenerateCsvHeader(IUANode node) => string.Join(CsvSeparator, GetTagPropertiesNames(node));

    private List<string> GetPropertyInfoFromTag<T>(T tagType, List<string> tagProperties)
    {
        try
        {
            Dictionary<string, string> tagPropertiesDict = new();
            tagProperties = tagProperties.Distinct().ToList();

            switch (tagType)
            {
                case FTOptix.CommunicationDriver.Tag:
                    var castTagType = tagType as FTOptix.CommunicationDriver.Tag;
                    tagPropertiesDict.Add(tagProperties[0], castTagType.GetType().FullName);
                    tagPropertiesDict.Add(tagProperties[1], castTagType.BrowseName);
                    tagPropertiesDict.Add(tagProperties[2], GetBrowsePath(startingNode, castTagType, "/"));
                    tagPropertiesDict.Add(tagProperties[3], InformationModel.Get(castTagType.DataType).BrowseName);
                    string tagArrayDim;

                    if (castTagType.ArrayDimensions.Length != 0)
                    {
                        tagArrayDim = castTagType.ArrayDimensions.Length == 1
                            ? castTagType.ArrayDimensions[0].ToString()
                            : castTagType.ArrayDimensions[0].ToString() + ArrayLengthSeparator + castTagType.ArrayDimensions[1].ToString();
                    }
                    else
                    {
                        tagArrayDim = string.Empty;
                    }
                    tagPropertiesDict.Add(tagProperties[4], tagArrayDim);
                    for (var i = 5; i < tagProperties.Count; i++)
                    {
                        var property = tagProperties[i];
                        var propertyValue = GetPropertyValue(castTagType, property);
                        tagPropertiesDict.Add(property, propertyValue == null ? string.Empty : propertyValue.ToString());
                    }
                    break;

                case FTOptix.CommunicationDriver.TagStructure:
                    var tagStructure = tagType as FTOptix.CommunicationDriver.TagStructure;
                    tagPropertiesDict.Add(tagProperties[0], tagStructure.GetType().FullName);
                    tagPropertiesDict.Add(tagProperties[1], tagStructure.BrowseName);
                    tagPropertiesDict.Add(tagProperties[2], GetBrowsePath(startingNode, tagStructure, "/"));
                    tagPropertiesDict.Add(tagProperties[3], string.Empty);

                    if (tagStructure.ArrayDimensions.Length == 0)
                    {
                        tagPropertiesDict.Add(tagProperties[4], string.Empty);
                    }
                    else
                    {
                        var tagStructureArrayDim = new StringBuilder();
                        for (int i = 0; i < tagStructure.ArrayDimensions.Length; i++)
                        {
                            _ = tagStructureArrayDim.Append(tagStructure.ArrayDimensions[0]);
                            if (i != tagStructure.ArrayDimensions.Length - 1)
                            {
                                _ = tagStructureArrayDim.Append('|');
                            }
                        }
                        tagPropertiesDict.Add(tagProperties[4], tagStructureArrayDim.ToString());
                    }
                    break;

                case FTOptix.Core.Folder folderToWrite:
                    tagPropertiesDict.Add(tagProperties[0], folderToWrite.GetType().FullName);
                    tagPropertiesDict.Add(tagProperties[1], folderToWrite.BrowseName);
                    tagPropertiesDict.Add(tagProperties[2], GetBrowsePath(startingNode, folderToWrite, "/"));
                    break;
            }

            return tagPropertiesDict.Select(kv => kv.Value).ToList();
        }
        catch (Exception ex)
        {
            Log.Error(MethodBase.GetCurrentMethod().Name, ex.Message);
            return new List<string>();
        }
    }

    private static void GetTagsAndStructures(IUANode startingNode, ref ElementsToExport elementsToExport)
    {
        foreach (var tag in startingNode.Children)
        {
            switch (tag)
            {
                case FTOptix.CommunicationDriver.Tag tagToAdd:
                    elementsToExport.TagsList.Add(tagToAdd);
                    break;

                case FTOptix.CommunicationDriver.TagStructure tagStructureToAdd:
                    elementsToExport.StructuresList.Add(tagStructureToAdd);
                    GetTagsAndStructures(tag, ref elementsToExport);
                    break;

                case FTOptix.Core.Folder folderToAdd:
                    if (manageSubFolders)
                    {
                        elementsToExport.FoldersList.Add(folderToAdd);
                    }
                    GetTagsAndStructures(tag, ref elementsToExport);
                    break;

                default:
                    GetTagsAndStructures(tag, ref elementsToExport);
                    break;
            }
        }
    }

    private static string GetBrowseName(string[] values, string[] header) => values[GetElementIndex(header, customTagsPropertiesNames[1])];

    private static string GetBrowsePath(IUANode startingNode, IUANode uaNode, string separator)
    {
        var browsePath = string.Empty;
        var isStartingNode = uaNode.NodeId == startingNode.NodeId;

        return isStartingNode
            ? startingNode.BrowseName + browsePath
            : GetBrowsePath(startingNode, uaNode.Owner, separator) + separator + uaNode.BrowseName;
    }

    private static string GetBrowsePath(string[] values, string[] header) => values[GetElementIndex(header, customTagsPropertiesNames[2])];

    private static string GetDataTypeString(string[] values, string[] header) => values[GetElementIndex(header, customTagsPropertiesNames[3])];

    private static string GetArrayLengthString(string[] values, string[] header) => values[GetElementIndex(header, customTagsPropertiesNames[4])];

    private static void SetPropertyValue(FTOptix.CommunicationDriver.Tag tag, PropertyInfo propertyInfo, object val) => SetPropertyValue(tag, propertyInfo.Name, val);

    private static void SetPropertyValue(FTOptix.CommunicationDriver.Tag tag, string propertyName, object val) => tag.GetType().GetProperty(propertyName).SetValue(tag, val);

    private static void SetPropertyValue(IUANode tag, string propertyName, object val) => tag.GetType().GetProperty(propertyName).SetValue(tag, val);

    private static PropertyInfo GetProperty<T>(T tag, string propertyName) => tag.GetType().GetProperty(propertyName);

    private static object GetPropertyValue<T>(T tag, string propertyName) => GetProperty(tag, propertyName).GetValue(tag);

    private static NodeId GetOpcUaDataType(string tagDataTypeString)
    {
        // Create the regex for finding type ignoring cases
        Regex regexPath = new($@"(?i)\b{tagDataTypeString}\b");
        // With the regex check inside the Fields or OpcUA.DataType for get the NodeID of UA Type
        var nodeIdType = (NodeId) typeof(UAManagedCore.OpcUa.DataTypes).GetFields().First(x => regexPath.Match(x.Name).Success && x.FieldType == typeof(NodeId)).GetValue(null);
        // in case of success, return the NodeId
        if (nodeIdType != null)
            return nodeIdType;

        // If no native DataType could be found, try with DataTypesHelper
        var tagNetType = DataTypesHelper.GetDataTypeIdByName(tagDataTypeString) ?? throw new TypeAccessException($"Type corresponding to {tagDataTypeString} was not found in OPCUA namespace");
        return tagNetType;
    }

    #endregion private methods

    private readonly string csvFilePath;
    private readonly IUANode startingNode;
    private const string CsvSeparator = ";";
    private const string ArrayLengthSeparator = ",";
    private int tagsCreated = 0;
    private int tagsUpdated = 0;
    private int tagStructuresCreated = 0;
    private int foldersCreated = 0;
    private static bool manageSubFolders;
    private static readonly List<string> customTagsPropertiesNames = new() { "Type", "BrowseName", "BrowsePath", "NodeDataType", "ArrayLength" };
    private readonly string driverTypeName;
    private readonly Dictionary<string, Type> tagsTypeMapping = new()
    {
        { typeof(FTOptix.S7TCP.Tag).FullName, typeof(FTOptix.S7TCP.Tag) },
        { typeof(FTOptix.S7TiaProfinet.Tag).FullName, typeof(FTOptix.S7TiaProfinet.Tag) },
        { typeof(FTOptix.CODESYS.Tag).FullName, typeof(FTOptix.CODESYS.Tag) },
        { typeof(FTOptix.Modbus.Tag).FullName, typeof(FTOptix.Modbus.Tag) },
        { typeof(FTOptix.RAEtherNetIP.Tag).FullName, typeof(FTOptix.RAEtherNetIP.Tag) },
        { typeof(FTOptix.MelsecFX3U.Tag).FullName, typeof(FTOptix.MelsecFX3U.Tag) },
        { typeof(FTOptix.OmronEthernetIP.Tag).FullName, typeof(FTOptix.OmronEthernetIP.Tag) },
        { typeof(FTOptix.OmronFins.Tag).FullName, typeof(FTOptix.OmronFins.Tag) },
        { typeof(FTOptix.MelsecQ.Tag).FullName, typeof(FTOptix.MelsecQ.Tag) },
        { typeof(FTOptix.TwinCAT.Tag).FullName, typeof(FTOptix.TwinCAT.Tag) },
        { typeof(FTOptix.MicroController.Tag).FullName, typeof(FTOptix.MicroController.Tag) }
    };
    private enum ValidationResultCode
    {
        Success,
        FoundCommDriverType,
        FoundCommStationType,
        NothingFound
    }

    private struct ElementsToExport
    {
        public ElementsToExport()
        {
            TagsList = new List<Tag>();
            StructuresList = new List<TagStructure>();
            FoldersList = new List<Folder>();
        }

        public List<FTOptix.CommunicationDriver.Tag> TagsList { get; set; }
        public List<FTOptix.CommunicationDriver.TagStructure> StructuresList { get; set; }
        public List<Folder> FoldersList { get; set; }
    }
}
