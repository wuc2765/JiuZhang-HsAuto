using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace HsAuto.Core.Automation.Native;

internal sealed class NativeEnumCatalog
{
	private readonly Dictionary<string, IReadOnlyDictionary<int, string>> _types = new Dictionary<string, IReadOnlyDictionary<int, string>>(StringComparer.Ordinal);

	public IReadOnlyDictionary<string, IReadOnlyDictionary<int, string>> Types => _types;

	public NativeEnumCatalog(string managedDirectory)
	{
		string[] array = new string[2] { "Assembly-CSharp.dll", "Assembly-CSharp-firstpass.dll" };
		foreach (string path in array)
		{
			using FileStream peStream = File.OpenRead(Path.Combine(managedDirectory, path));
			using PEReader peReader = new PEReader(peStream);
			MetadataReader metadataReader = peReader.GetMetadataReader();
			foreach (TypeDefinitionHandle typeDefinition2 in metadataReader.TypeDefinitions)
			{
				TypeDefinition typeDefinition = metadataReader.GetTypeDefinition(typeDefinition2);
				if (typeDefinition.BaseType.Kind != HandleKind.TypeReference)
				{
					continue;
				}
				TypeReference typeReference = metadataReader.GetTypeReference((TypeReferenceHandle)typeDefinition.BaseType);
				if (metadataReader.GetString(typeReference.Name) != "Enum" || metadataReader.GetString(typeReference.Namespace) != "System")
				{
					continue;
				}
				Dictionary<int, string> dictionary = new Dictionary<int, string>();
				foreach (FieldDefinitionHandle field in typeDefinition.GetFields())
				{
					FieldDefinition fieldDefinition = metadataReader.GetFieldDefinition(field);
					ConstantHandle defaultValue = fieldDefinition.GetDefaultValue();
					if (!defaultValue.IsNil)
					{
						Constant constant = metadataReader.GetConstant(defaultValue);
						BlobReader blobReader = metadataReader.GetBlobReader(constant.Value);
						if (constant.TypeCode == ConstantTypeCode.Int32)
						{
							dictionary.TryAdd(blobReader.ReadInt32(), metadataReader.GetString(fieldDefinition.Name));
						}
					}
				}
				string text = metadataReader.GetString(typeDefinition.Name);
				if (!typeDefinition.GetDeclaringType().IsNil)
				{
					text = metadataReader.GetString(metadataReader.GetTypeDefinition(typeDefinition.GetDeclaringType()).Name) + "." + text;
				}
				_types.TryAdd(text, dictionary);
			}
		}
	}

	public string Name(string type, int value)
	{
		if (!_types.TryGetValue(type, out IReadOnlyDictionary<int, string> value2) || !value2.TryGetValue(value, out var value3))
		{
			return value.ToString(CultureInfo.InvariantCulture);
		}
		return value3;
	}
}
