using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using Xora.Metadata;

namespace Xora.Tests
{
    /// <summary>
    /// Writes a sanitized metadata root (packages, descriptors, tables, extensions, views, forms, classes) whose XML has
    /// the same shape as the files under PackagesLocalDirectory (verified on the reference VM). Deleted on dispose.
    /// </summary>
    internal sealed class MetadataFixture : IDisposable
    {
        public MetadataFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "xora-fixture-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public ModelCatalog Catalog() => ModelCatalog.Load(new[] { Root });

        public AxMetadataRepository Repository() => new AxMetadataRepository(Catalog());

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, true);
            }
            catch (IOException)
            {
            }
        }

        public string Descriptor(string package, string model, string publisher = "Contoso", IEnumerable<string> modules = null, IEnumerable<string> models = null, string modelModule = null, int layer = 8)
        {
            var dir = Path.Combine(Root, package, "Descriptor");
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(Path.Combine(Root, package, model));
            string List(IEnumerable<string> items, string name) => items == null
                ? $"\t<{name} xmlns:d2p1=\"http://schemas.microsoft.com/2003/10/Serialization/Arrays\" i:nil=\"true\" />"
                : $"\t<{name} xmlns:d2p1=\"http://schemas.microsoft.com/2003/10/Serialization/Arrays\">\n" + string.Concat(items.Select(m => $"\t\t<d2p1:string>{m}</d2p1:string>\n")) + $"\t</{name}>";
            var file = Path.Combine(dir, model + ".xml");
            File.WriteAllText(file, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<AxModelInfo xmlns:i=""http://www.w3.org/2001/XMLSchema-instance"">
	<Customization>Allow</Customization>
	<DisplayName>{model}</DisplayName>
	<Layer>{layer}</Layer>
	<ModelModule>{modelModule ?? package}</ModelModule>
{List(models, "ModelReferences")}
{List(modules ?? new string[0], "ModuleReferences")}
	<Name>{model}</Name>
	<Publisher>{publisher}</Publisher>
</AxModelInfo>");
            return file;
        }

        private string Write(string package, string model, string folder, string name, string xml)
        {
            var dir = Path.Combine(Root, package, model, folder);
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, name + ".xml");
            File.WriteAllText(file, xml);
            return file;
        }

        public static string Methods(params (string Name, string Source)[] methods) =>
            "\t\t<Methods>\n" + string.Concat(methods.Select(m => $"\t\t\t<Method>\n\t\t\t\t<Name>{m.Name}</Name>\n\t\t\t\t<Source><![CDATA[\n{m.Source}\n]]></Source>\n\t\t\t</Method>\n")) + "\t\t</Methods>\n";

        private static string IndexXml(IEnumerable<(string Name, string[] Fields)> indexes) =>
            "\t<Indexes>\n" + string.Concat((indexes ?? new (string, string[])[0]).Select(i =>
                $"\t\t<AxTableIndex>\n\t\t\t<Name>{i.Name}</Name>\n\t\t\t<Fields>\n" +
                string.Concat(i.Fields.Select(f => $"\t\t\t\t<AxTableIndexField>\n\t\t\t\t\t<DataField>{f}</DataField>\n\t\t\t\t</AxTableIndexField>\n")) +
                "\t\t\t</Fields>\n\t\t</AxTableIndex>\n")) + "\t</Indexes>\n";

        private static string FieldXml(IEnumerable<string> fields) =>
            "\t<Fields>\n" + string.Concat(fields.Select(f => $"\t\t<AxTableField xmlns=\"\"\n\t\t\ti:type=\"AxTableFieldString\">\n\t\t\t<Name>{f}</Name>\n\t\t\t<ExtendedDataType>Name</ExtendedDataType>\n\t\t</AxTableField>\n")) + "\t</Fields>\n";

        public string Table(string package, string model, string name, string[] fields, (string Name, string[] Fields)[] indexes,
            (string Name, string Source)[] methods = null, string cacheLookup = null, bool perCompany = true, string tableType = null)
        {
            return Write(package, model, "AxTable", name, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<AxTable xmlns:i=""http://www.w3.org/2001/XMLSchema-instance"">
	<Name>{name}</Name>
	<SourceCode>
		<Declaration><![CDATA[
public class {name} extends common
{{
}}
]]></Declaration>
{Methods(methods ?? new (string, string)[0])}	</SourceCode>
	<Label>@Fixture:{name}</Label>
{(cacheLookup != null ? $"\t<CacheLookup>{cacheLookup}</CacheLookup>\n" : string.Empty)}{(perCompany ? string.Empty : "\t<SaveDataPerCompany>No</SaveDataPerCompany>\n")}{(tableType != null ? $"\t<TableType>{tableType}</TableType>\n" : string.Empty)}	<DeleteActions />
	<FieldGroups>
		<AxTableFieldGroup>
			<Name>AutoReport</Name>
			<Fields>
				<AxTableFieldGroupField>
					<DataField>{fields[0]}</DataField>
				</AxTableFieldGroupField>
			</Fields>
		</AxTableFieldGroup>
	</FieldGroups>
{FieldXml(fields)}	<FullTextIndexes />
{IndexXml(indexes)}	<Mappings />
	<Relations />
	<StateMachines />
</AxTable>");
        }

        public string TableExtension(string package, string model, string table, string[] fields, (string Name, string[] Fields)[] indexes)
        {
            var name = table + "." + model;
            return Write(package, model, "AxTableExtension", name, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<AxTableExtension xmlns:i=""http://www.w3.org/2001/XMLSchema-instance"">
	<Name>{name}</Name>
	<FieldGroupExtensions />
	<FieldGroups />
	<FieldModifications />
{FieldXml(fields)}	<FullTextIndexes />
{IndexXml(indexes)}	<Mappings />
	<PropertyModifications />
	<RelationExtensions />
	<RelationModifications />
	<Relations />
</AxTableExtension>");
        }

        /// <summary>A view over a chain of data sources: (table, joinMode) with the first one as root and each next one embedded in the previous.</summary>
        public string View(string package, string model, string name, params (string Table, string JoinMode)[] chain)
        {
            string Ds(int i)
            {
                if (i >= chain.Length)
                {
                    return string.Empty;
                }

                var element = i == 0 ? "AxQuerySimpleRootDataSource" : "AxQuerySimpleEmbeddedDataSource";
                return $@"<{element}>
<Name>{chain[i].Table}</Name>
<DynamicFields>Yes</DynamicFields>
<Table>{chain[i].Table}</Table>
<DataSources>
{Ds(i + 1)}
</DataSources>
<DerivedDataSources />
<Fields />
<Ranges />
{(i > 0 && chain[i].JoinMode != null ? $"<JoinMode>{chain[i].JoinMode}</JoinMode>" : string.Empty)}
<UseRelations>Yes</UseRelations>
<Relations />
</{element}>";
            }

            return Write(package, model, "AxView", name, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<AxView xmlns:i=""http://www.w3.org/2001/XMLSchema-instance"">
	<Name>{name}</Name>
	<SourceCode>
		<Declaration><![CDATA[
public class {name} extends common
{{
}}
]]></Declaration>
		<Methods />
	</SourceCode>
	<Fields />
	<Indexes />
	<Mappings />
	<Relations />
	<StateMachines />
	<ViewMetadata>
		<Name>Metadata</Name>
		<SourceCode>
			<Methods />
		</SourceCode>
		<DataSources>
{Ds(0)}
		</DataSources>
	</ViewMetadata>
</AxView>");
        }

        public string Class(string package, string model, string name, string declaration, params (string Name, string Source)[] methods)
        {
            return Write(package, model, "AxClass", name, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<AxClass xmlns:i=""http://www.w3.org/2001/XMLSchema-instance"">
	<Name>{name}</Name>
	<SourceCode>
		<Declaration><![CDATA[
{declaration ?? "class " + name + "\n{\n}"}
]]></Declaration>
{Methods(methods)}	</SourceCode>
</AxClass>");
        }

        public sealed class FormDs
        {
            public string Name;
            public string Table;
            public string JoinSource;
            public string LinkType;
        }

        public string Form(string package, string model, string name, FormDs[] dataSources, int tabPages = 0, (string Grid, string Ds, string Column, string Method)[] gridMethods = null,
            (string Name, string Source)[] formMethods = null, (string Ds, string Name, string Source)[] dsMethods = null)
        {
            var sourceDs = (dsMethods ?? new (string, string, string)[0]).GroupBy(m => m.Ds).Select(g =>
                $"\t\t\t<DataSource>\n\t\t\t\t<Name>{g.Key}</Name>\n" + Methods(g.Select(m => (m.Name, m.Source)).ToArray()).Replace("\t\t<Methods>", "\t\t\t\t<Methods>") + "\t\t\t\t<Fields />\n\t\t\t</DataSource>\n");
            var tabs = string.Concat(Enumerable.Range(1, tabPages).Select(i => $"\t\t\t\t\t<AxFormControl xmlns=\"\"\n\t\t\t\t\t\ti:type=\"AxFormTabPageControl\">\n\t\t\t\t\t\t<Name>TabPage{i}</Name>\n\t\t\t\t\t\t<Controls />\n\t\t\t\t\t</AxFormControl>\n"));
            var grids = string.Concat((gridMethods ?? new (string, string, string, string)[0]).GroupBy(g => g.Grid).Select(g =>
                $"\t\t\t<AxFormControl xmlns=\"\"\n\t\t\t\ti:type=\"AxFormGridControl\">\n\t\t\t\t<Name>{g.Key}</Name>\n\t\t\t\t<DataSource>{g.First().Ds}</DataSource>\n\t\t\t\t<Controls>\n" +
                string.Concat(g.Select(c => $"\t\t\t\t\t<AxFormControl xmlns=\"\"\n\t\t\t\t\t\ti:type=\"AxFormStringControl\">\n\t\t\t\t\t\t<Name>{c.Column}</Name>\n\t\t\t\t\t\t<DataMethod>{c.Method}</DataMethod>\n\t\t\t\t\t\t<DataSource>{c.Ds}</DataSource>\n\t\t\t\t\t</AxFormControl>\n")) +
                "\t\t\t\t</Controls>\n\t\t\t</AxFormControl>\n"));
            return Write(package, model, "AxForm", name, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<AxForm xmlns:i=""http://www.w3.org/2001/XMLSchema-instance"" xmlns=""Microsoft.Dynamics.AX.Metadata.V6"">
	<Name>{name}</Name>
	<SourceCode>
{Methods(new[] { ("classDeclaration", "[Form]\npublic class " + name + " extends FormRun\n{\n}") }.Concat(formMethods ?? new (string, string)[0]).ToArray()).Replace("\t\t<Methods>", "\t\t<Methods xmlns=\"\">")}		<DataSources xmlns="""">
{string.Concat(sourceDs)}		</DataSources>
		<DataControls xmlns="""" />
		<Members xmlns="""" />
	</SourceCode>
	<DataSources>
{string.Concat(dataSources.Select(d => $"\t\t<AxFormDataSource xmlns=\"\">\n\t\t\t<Name>{d.Name}</Name>\n\t\t\t<Table>{d.Table}</Table>\n\t\t\t<Fields>\n\t\t\t</Fields>\n\t\t\t<ReferencedDataSources />\n" + (d.JoinSource != null ? $"\t\t\t<JoinSource>{d.JoinSource}</JoinSource>\n" : string.Empty) + (d.LinkType != null ? $"\t\t\t<LinkType>{d.LinkType}</LinkType>\n" : string.Empty) + "\t\t\t<DataSourceLinks />\n\t\t\t<DerivedDataSources />\n\t\t</AxFormDataSource>\n"))}	</DataSources>
	<Design>
		<Pattern xmlns="""">Custom</Pattern>
		<Controls xmlns="""">
			<AxFormControl xmlns=""""
				i:type=""AxFormTabControl"">
				<Name>Tab</Name>
				<Controls>
{tabs}				</Controls>
			</AxFormControl>
{grids}		</Controls>
	</Design>
	<Parts />
</AxForm>");
        }

        public string Project(string file, string model, params string[] includes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<Project ToolsVersion=""14.0"" DefaultTargets=""Build"" xmlns=""http://schemas.microsoft.com/developer/msbuild/2003"">
  <PropertyGroup>
    <Configuration Condition="" '$(Configuration)' == '' "">Debug</Configuration>
{(model != null ? $"    <Model>{SecurityElement.Escape(model)}</Model>\n" : string.Empty)}    <Name>{Path.GetFileNameWithoutExtension(file)}</Name>
  </PropertyGroup>
  <ItemGroup>
    <Folder Include=""Classes\"" />
  </ItemGroup>
  <ItemGroup>
{string.Concat(includes.Select(i => $"    <Content Include=\"{i}\">\n      <SubType>Content</SubType>\n      <Name>{i.Substring(i.IndexOf('\\') + 1)}</Name>\n    </Content>\n"))}  </ItemGroup>
</Project>");
            return file;
        }
    }
}
