#:property JsonSerializerIsReflectionEnabledByDefault=true
// Usage: dotnet run --file GenerateSchema.cs -- <SolutionPath> <EntityLogicalName> [OutputPath]

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: dotnet run --file GenerateSchema.cs -- <SolutionPath> <EntityLogicalName> [OutputPath]");
    return;
}

var solutionPath = args[0];
var entityLogicalName = args[1];
var outputPath = args.Length > 2 ? args[2] : Directory.GetCurrentDirectory();

// ── Load Entity.xml ───────────────────────────────────────────────────────────
var entityXmlPath = Path.Combine(solutionPath, "__solution-root-path__", "Entities", entityLogicalName, "Entity.xml");
if (!File.Exists(entityXmlPath))
{
    Console.Error.WriteLine($"Entity.xml not found: {entityXmlPath}");
    return;
}

var doc = XDocument.Load(entityXmlPath);
var entityNode = doc.Root.Element("EntityInfo").Element("entity");
var entitySetName = entityNode.Element("EntitySetName").Value;
var entityName = entityNode.Attribute("Name").Value;

// Collection display name (title)
var collectionTitle = entityNode.Element("LocalizedCollectionNames")
    ?.Elements("LocalizedCollectionName")
    .FirstOrDefault(e => e.Attribute("languagecode")?.Value == "1033")
    ?.Attribute("description")?.Value ?? entitySetName;

// ── Parse attributes ──────────────────────────────────────────────────────────
string primaryKeyName = null;
string primaryNameField = null;
var attrs = new List<AttrInfo>();

foreach (var attr in entityNode.Element("attributes").Elements("attribute"))
{
    var info = new AttrInfo
    {
        PhysicalName = attr.Attribute("PhysicalName")?.Value ?? "",
        LogicalName = attr.Element("LogicalName")?.Value ?? "",
        Type = attr.Element("Type")?.Value ?? "",
        RequiredLevel = attr.Element("RequiredLevel")?.Value ?? "none",
        ValidForCreateApi = attr.Element("ValidForCreateApi")?.Value == "1",
        ValidForUpdateApi = attr.Element("ValidForUpdateApi")?.Value == "1",
        IsCustomField = attr.Element("IsCustomField")?.Value == "1",
        IsLogical = attr.Element("IsLogical")?.Value == "1",
        HasDisplayMask = !string.IsNullOrEmpty(attr.Element("DisplayMask")?.Value),
        DisplayName = attr.Element("displaynames")?.Elements("displayname")
            .FirstOrDefault(e => e.Attribute("languagecode")?.Value == "1033")
            ?.Attribute("description")?.Value ?? "",
    };

    // Check if primary name
    var displayMask = attr.Element("DisplayMask")?.Value ?? "";
    if (displayMask.Contains("PrimaryName"))
        primaryNameField = info.LogicalName;

    // MaxLength for string types
    var maxLenEl = attr.Element("MaxLength");
    if (maxLenEl != null && int.TryParse(maxLenEl.Value, out int ml))
        info.MaxLength = ml;

    // Parse inline option sets (picklist, multi-select, state, status and the two options of a bit)
    var optEl = attr.Element("optionset");
    if (optEl != null)
    {
        info.Options = new List<(int val, string label, string color)>();
        info.OptionSetDisplayName = optEl.Element("displaynames")?.Elements("displayname")
            .FirstOrDefault(e => e.Attribute("languagecode")?.Value == "1033")
            ?.Attribute("description")?.Value ?? info.DisplayName;
        info.IsGlobalOptionSet = false;

        foreach (var s in optEl.Descendants("state"))
            info.Options.Add(ParseOption(s));
        foreach (var s in optEl.Descendants("status"))
            info.Options.Add(ParseOption(s));
        foreach (var o in optEl.Elements("options").Elements("option"))
            info.Options.Add(ParseOption(o));
    }

    // Global option set
    var globalRef = attr.Element("OptionSetName");
    if (globalRef != null && !string.IsNullOrEmpty(globalRef.Value))
    {
        info.IsGlobalOptionSet = true;
        var globalPath = Path.Combine(solutionPath, "__solution-root-path__", "OptionSets", globalRef.Value + ".xml");
        if (File.Exists(globalPath))
        {
            var gDoc = XDocument.Load(globalPath);
            info.Options = new List<(int val, string label, string color)>();
            info.OptionSetDisplayName = gDoc.Root.Element("displaynames")?.Elements("displayname")
                .FirstOrDefault(e => e.Attribute("languagecode")?.Value == "1033")
                ?.Attribute("description")?.Value ?? info.DisplayName;
            foreach (var o in gDoc.Root.Elements("options").Elements("option"))
                info.Options.Add(ParseOption(o));
        }
    }

    if (info.Type == "primarykey")
        primaryKeyName = info.LogicalName;

    attrs.Add(info);
}

// ── Build properties ──────────────────────────────────────────────────────────
var properties = new SortedDictionary<string, JsonObject>();
var requiredFields = new SortedSet<string>();

// ── Parse relationships ───────────────────────────────────────────────────────
// A lookup's target table and its navigation property live in the solution's relationship files, not in
// Entity.xml. Every file is read: a relationship is stored under either of the two tables' names.
var lookupTargets = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
var lookupNavigationProperties = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
var relationshipsPath = Path.Combine(solutionPath, "__solution-root-path__", "Other", "Relationships");
if (Directory.Exists(relationshipsPath))
{
    foreach (var file in Directory.GetFiles(relationshipsPath, "*.xml"))
    {
        foreach (var rel in XDocument.Load(file).Descendants("EntityRelationship"))
        {
            if (rel.Element("EntityRelationshipType")?.Value != "OneToMany") continue;
            if (!string.Equals(rel.Element("ReferencingEntityName")?.Value, entityName, StringComparison.OrdinalIgnoreCase)) continue;
            var attributeName = rel.Element("ReferencingAttributeName")?.Value;
            var target = rel.Element("ReferencedEntityName")?.Value;
            if (string.IsNullOrEmpty(attributeName) || string.IsNullOrEmpty(target)) continue;

            Add(lookupTargets, attributeName, target.ToLowerInvariant());
            // The referencing side's role (type 1) names the single-valued navigation property, the
            // one a "<navigation property>@odata.bind" sets
            var navigationProperty = rel.Descendants("EntityRelationshipRole")
                .FirstOrDefault(r => r.Element("RelationshipRoleType")?.Value == "1")
                ?.Element("NavigationPropertyName")?.Value;
            if (!string.IsNullOrEmpty(navigationProperty))
                Add(lookupNavigationProperties, attributeName, navigationProperty);
        }
    }
}

// Type mapping: Entity.xml's attribute type to the AttributeTypeName Dataverse reports, which is what the
// Power Apps CLI writes as x-ms-dataverse-type when it adds a data source from a live environment
string MapType(string t) => t switch
{
    "nvarchar" => "StringType",
    "ntext" => "MemoType",
    "int" => "IntegerType",
    "bigint" => "BigIntType",
    "decimal" => "DecimalType",
    "float" => "DoubleType",
    "money" => "MoneyType",
    "bit" => "BooleanType",
    "datetime" => "DateTimeType",
    "lookup" => "LookupType",
    "customer" => "CustomerType",
    "owner" => "OwnerType",
    "primarykey" => "UniqueidentifierType",
    "uniqueidentifier" => "UniqueidentifierType",
    "state" => "StateType",
    "status" => "StatusType",
    "picklist" => "PicklistType",
    "multiselectpicklist" => "MultiSelectPicklistType",
    "image" => "ImageType",
    "file" => "FileType",
    "virtual" => "VirtualType",
    "partylist" => "PartyListType",
    "entityname" => "EntityNameType",
    _ => "StringType"
};

// x-ms-optionSetType: Dataverse's OptionSet.OptionSetType (a multi-select choice reports Picklist)
string OptionSetType(string t) => t switch
{
    "state" => "State",
    "status" => "Status",
    "bit" => "Boolean",
    _ => "Picklist"
};

bool HasOptionSet(string t) => t is "state" or "status" or "picklist" or "multiselectpicklist" or "bit";
bool HasMaxLength(string t) => t is "nvarchar" or "ntext";

// Schema name: system use PhysicalName, custom use logicalName, primarykey gets Id
string SchemaName(AttrInfo a)
{
    if (a.Type == "primarykey")
    {
        // udpp_warehouseitemid -> udpp_warehouseitemId
        if (a.LogicalName.EndsWith("id"))
            return a.LogicalName.Substring(0, a.LogicalName.Length - 2) + "Id";
        return a.PhysicalName;
    }
    return a.IsCustomField ? a.LogicalName : a.PhysicalName;
}

bool IsReadOnly(AttrInfo a) => !a.ValidForCreateApi && !a.ValidForUpdateApi && a.Type != "primarykey";
bool IsRequired(AttrInfo a) => a.RequiredLevel == "required" || a.RequiredLevel == "systemrequired";

var systemUserLookups = new HashSet<string> { "createdby", "createdonbehalfby", "modifiedby", "modifiedonbehalfby" };

foreach (var a in attrs)
{
    // ── Main property ─────────────────────────────────────────────────────
    var prop = new JsonObject { ["type"] = "string", ["title"] = a.DisplayName };
    prop["x-ms-dataverse-attribute"] = a.LogicalName;
    prop["x-ms-dataverse-type"] = MapType(a.Type);
    prop["x-ms-schema-name"] = SchemaName(a);

    if (a.Type == "primarykey")
    {
        prop["x-ms-dataverse-primary-id"] = true;
        prop["required"] = true;
        prop["x-ms-keyType"] = "primary";
        requiredFields.Add(a.LogicalName);
    }
    else
    {
        if (IsReadOnly(a))
            prop["x-ms-read-only"] = true;
        if (a.LogicalName == primaryNameField)
            prop["x-ms-dataverse-primary-name"] = true;
        if (IsRequired(a))
        {
            prop["required"] = true;
            requiredFields.Add(a.LogicalName);
        }
        if (HasMaxLength(a.Type) && a.MaxLength > 0)
            prop["maxLength"] = a.MaxLength;
    }

    // Lookups: the navigation property a "@odata.bind" sets, as the Power Apps CLI writes it, and the
    // tables the lookup can point at (Dataverse's Targets). The CLI's schema has no targets, so they go
    // under our own x-talxis- key rather than one in Microsoft's x-ms- namespace that could clash later
    if (a.Type == "lookup" || a.Type == "customer")
    {
        if (lookupNavigationProperties.TryGetValue(a.LogicalName, out var navigationProperties))
            prop["x-ms-dataverse-navigation-properties"] = new JsonArray(navigationProperties.Select(n => (JsonNode)n).ToArray());
        if (lookupTargets.TryGetValue(a.LogicalName, out var targets))
            prop["x-talxis-targets"] = new JsonArray(targets.Select(t => (JsonNode)t).ToArray());
    }

    // Option set fields
    if (HasOptionSet(a.Type) && a.Options != null)
    {
        var enumArr = new JsonArray();
        var valArr = new JsonArray();
        var colorArr = new JsonArray();
        // A bit lists its two options as the CLI does: false first, then true
        var orderedOptions = a.Type == "bit" ? a.Options.OrderBy(o => o.val).ToList() : a.Options;
        foreach (var (v, l, c) in orderedOptions)
        {
            enumArr.Add(l);
            valArr.Add(v);
            colorArr.Add(string.IsNullOrEmpty(c) ? null : (JsonNode)c);
        }
        prop["enum"] = enumArr;
        prop["x-ms-enum-values"] = valArr;
        prop["Color"] = colorArr;
        prop["x-ms-optionsetmetadataid"] = Guid.NewGuid().ToString();
        prop["x-ms-isGlobal"] = a.IsGlobalOptionSet;
        prop["x-ms-optionsetdisplayname"] = a.OptionSetDisplayName ?? a.DisplayName;
        prop["x-ms-optionSetType"] = OptionSetType(a.Type);
    }

    properties[a.LogicalName] = prop;

    // ── Virtual / derived properties ──────────────────────────────────────
    if (a.Type == "owner")
    {
        // owneridname
        AddStringVirtual(properties, requiredFields, a.LogicalName + "name",
            "OwnerIdName", readOnly: true, required: true, maxLen: 100, attributeOf: a.LogicalName);
        // owneridtype
        var typeProp = new JsonObject
        {
            ["type"] = "string",
            ["title"] = a.LogicalName + "type",
            ["x-ms-dataverse-attribute"] = a.LogicalName + "type",
            ["x-ms-dataverse-type"] = "EntityNameType",
            ["x-ms-schema-name"] = "OwnerIdType",
            ["required"] = true
        };
        properties[a.LogicalName + "type"] = typeProp;
        requiredFields.Add(a.LogicalName + "type");
        // owneridyominame
        AddStringVirtual(properties, requiredFields, a.LogicalName + "yominame",
            "OwnerIdYomiName", readOnly: true, required: true, maxLen: 100, attributeOf: a.LogicalName);
    }
    else if (a.Type == "lookup" && !a.IsCustomField && !a.IsLogical && a.HasDisplayMask)
    {
        // {name}name
        AddStringVirtual(properties, requiredFields, a.LogicalName + "name",
            a.PhysicalName + "Name", readOnly: true, required: false, maxLen: 100, attributeOf: a.LogicalName);
        // yominame for user lookups
        if (systemUserLookups.Contains(a.LogicalName))
        {
            AddStringVirtual(properties, requiredFields, a.LogicalName + "yominame",
                a.PhysicalName + "YomiName", readOnly: true, required: true, maxLen: 100, attributeOf: a.LogicalName);
        }
    }
    else if (a.Type == "lookup" && !a.IsCustomField && !a.IsLogical && a.LogicalName == "owningbusinessunit")
    {
        // owningbusinessunitname — already covered by HasDisplayMask check above, but just in case
    }
    else if (a.Type == "lookup" && a.IsCustomField)
    {
        // Custom lookup: {name}name
        AddStringVirtual(properties, requiredFields, a.LogicalName + "name",
            a.LogicalName + "Name", readOnly: true, required: false, maxLen: 100, attributeOf: a.LogicalName);
    }

    // owningbusinessunitname for owningbusinessunit
    if (a.LogicalName == "owningbusinessunit")
    {
        AddStringVirtual(properties, requiredFields, "owningbusinessunitname",
            "OwningBusinessUnitName", readOnly: true, required: true, maxLen: 100, attributeOf: a.LogicalName);
    }

    // Option set name virtual
    if (HasOptionSet(a.Type))
    {
        string sn = a.IsCustomField ? a.LogicalName + "Name" : a.LogicalName + "Name";
        // For statecode/statuscode: statecodeName, statuscodeName
        // For custom: udpp_packagetypeName
        var virtualProp = new JsonObject
        {
            ["type"] = "string",
            ["title"] = a.LogicalName + "name",
            ["x-ms-dataverse-attribute"] = a.LogicalName + "name",
            ["x-ms-dataverse-type"] = "VirtualType",
            ["x-ms-schema-name"] = (a.IsCustomField ? a.LogicalName : a.LogicalName) + "Name",
            ["x-ms-dataverse-attribute-of"] = a.LogicalName,
            ["x-ms-read-only"] = true
        };
        properties[a.LogicalName + "name"] = virtualProp;
    }
}

// ── versionnumber (always present) ────────────────────────────────────────────
properties["versionnumber"] = new JsonObject
{
    ["type"] = "string",
    ["title"] = "Version Number",
    ["x-ms-dataverse-attribute"] = "versionnumber",
    ["x-ms-dataverse-type"] = "BigIntType",
    ["x-ms-schema-name"] = "VersionNumber",
    ["x-ms-read-only"] = true
};

// ── Build JSON structure ──────────────────────────────────────────────────────
var propsObj = new JsonObject();
foreach (var kvp in properties)
    propsObj[kvp.Key] = kvp.Value;

var reqArr = new JsonArray();
foreach (var r in requiredFields)
    reqArr.Add(r);

var itemsObj = new JsonObject
{
    ["type"] = "object",
    ["x-ms-dataverse-entity"] = true,
    ["x-ms-dataverse-entityset"] = entitySetName,
    ["x-ms-dataverse-primary-id"] = primaryKeyName,
    ["x-ms-dataverse-primary-name"] = primaryNameField ?? "udpp_name",
    ["properties"] = propsObj,
    ["required"] = reqArr
};

var schemaObj = new JsonObject
{
    ["type"] = "array",
    ["items"] = itemsObj
};

var root = new JsonObject
{
    ["name"] = entityName,
    ["title"] = collectionTitle,
    ["schema"] = schemaObj
};

// ── Write output ──────────────────────────────────────────────────────────────
if (!Directory.Exists(outputPath))
    Directory.CreateDirectory(outputPath);

// File name: entitySetName without prefix (e.g. "udpp_warehouseitems" -> find noPrefixName from entitySetName)
// Actually the file name pattern uses the part after prefix for DataSource name
// warehouseitems.Schema.json, warehousetransactions.Schema.json
// EntitySetName = udpp_warehouseitems -> strip "udpp_" -> warehouseitems
var noPrefixName = entitySetName;
var underscoreIdx = entitySetName.IndexOf('_');
if (underscoreIdx >= 0)
    noPrefixName = entitySetName.Substring(underscoreIdx + 1);

var outputFile = Path.Combine(outputPath, noPrefixName + ".Schema.json");

var options = new JsonSerializerOptions { WriteIndented = true };
var json = root.ToJsonString(options);
File.WriteAllText(outputFile, json);
Console.WriteLine($"Generated: {outputFile}");

// ── Helpers ───────────────────────────────────────────────────────────────────
void AddStringVirtual(SortedDictionary<string, JsonObject> props, SortedSet<string> req,
    string logicalName, string schemaName, bool readOnly, bool required, int maxLen, string attributeOf = null)
{
    var p = new JsonObject
    {
        ["type"] = "string",
        ["title"] = logicalName,
        ["x-ms-dataverse-attribute"] = logicalName,
        ["x-ms-dataverse-type"] = "StringType",
        ["x-ms-schema-name"] = schemaName,
    };
    // The column this one describes (a lookup's or owner's name), as Dataverse's AttributeOf reports it
    if (attributeOf != null) p["x-ms-dataverse-attribute-of"] = attributeOf;
    if (readOnly) p["x-ms-read-only"] = true;
    if (required) { p["required"] = true; req.Add(logicalName); }
    if (maxLen > 0) p["maxLength"] = maxLen;
    props[logicalName] = p;
}

(int val, string label, string color) ParseOption(XElement option)
{
    var value = int.Parse(option.Attribute("value").Value);
    var label = option.Descendants("label").FirstOrDefault()?.Attribute("description")?.Value ?? "";
    return (value, label, option.Attribute("Color")?.Value);
}

void Add(Dictionary<string, SortedSet<string>> map, string key, string value)
{
    if (!map.TryGetValue(key, out var set)) map[key] = set = new SortedSet<string>(StringComparer.Ordinal);
    set.Add(value);
}

class AttrInfo
{
    public string PhysicalName;
    public string LogicalName;
    public string Type;
    public string RequiredLevel;
    public bool ValidForCreateApi;
    public bool ValidForUpdateApi;
    public bool IsCustomField;
    public bool IsLogical;
    public bool HasDisplayMask;
    public string DisplayName;
    public int MaxLength;
    public List<(int val, string label, string color)> Options;
    public string OptionSetDisplayName;
    public bool IsGlobalOptionSet;
}
