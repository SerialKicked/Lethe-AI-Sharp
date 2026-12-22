// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;

namespace OpenAI.Extensions
{
    internal static class TypeExtensions
    {
        public static JsonObject GenerateJsonSchema(this MethodInfo methodInfo, JsonSerializerOptions options = null)
        {
            var schema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject()
            };
            var requiredParameters = new JsonArray();
            var parameters = methodInfo.GetParameters();

            foreach (var parameter in parameters)
            {
                if (parameter.ParameterType == typeof(CancellationToken)) { continue; }

                if (string.IsNullOrWhiteSpace(parameter.Name))
                {
                    throw new InvalidOperationException($"Failed to find a valid parameter name for {methodInfo.DeclaringType}.{methodInfo.Name}()");
                }

                if (!parameter.HasDefaultValue)
                {
                    requiredParameters.Add(parameter.Name);
                }

                schema["properties"]![parameter.Name] = GenerateJsonSchema(parameter.ParameterType, schema, options);

                var functionParameterAttribute = parameter.GetCustomAttribute<FunctionParameterAttribute>();

                if (functionParameterAttribute != null)
                {
                    schema["properties"]![parameter.Name]!["description"] = functionParameterAttribute.Description;
                }
            }

            if (requiredParameters.Count > 0)
            {
                schema["required"] = requiredParameters;
            }

            schema["additionalProperties"] = false;
            return schema;
        }

        public static JsonObject GenerateJsonSchema(this Type type, JsonSerializerOptions options = null)
        {
            var schema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject()
            };

            var requiredProperties = new JsonArray();
            var visiting = new HashSet<Type> { type };
            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

            foreach (var property in properties)
            {
                if (IsIgnoredMember(property))
                {
                    continue;
                }

                var propertyNameAttribute = property.GetCustomAttribute<JsonPropertyNameAttribute>();
                var propertyName = propertyNameAttribute?.Name ?? property.Name;
                requiredProperties.Add(propertyName);
                var propSchema = GenerateJsonSchema(property.PropertyType, schema, options, visiting, type);
                ApplyMemberAttributes(propSchema, property);
                schema["properties"]![propertyName] = propSchema;
            }

            if (requiredProperties.Count > 0)
            {
                schema["required"] = requiredProperties;
            }

            schema["additionalProperties"] = false;
            return schema;
        }

        public static JsonObject GenerateJsonSchema(this Type type, JsonObject rootSchema, JsonSerializerOptions options = null)
            => GenerateJsonSchema(type, rootSchema, options, null, null);

        private static JsonObject GenerateJsonSchema(this Type type, JsonObject rootSchema, JsonSerializerOptions options, HashSet<Type>? visiting, Type? rootType)
        {
            options ??= OpenAIClient.JsonSerializationOptions;
            visiting ??= [];
            var schema = new JsonObject();
            type = UnwrapNullableType(type);

            if (type.TryGetSimpleTypeSchema(out var schemaType))
            {
                schema["type"] = schemaType;

                if (type == typeof(DateTime) ||
                    type == typeof(DateTimeOffset))
                {
                    schema["format"] = "date-time";
                }
                else if (type == typeof(Guid))
                {
                    schema["format"] = "uuid";
                }
            }
            else if (type.IsEnum)
            {
                schema["type"] = "string";
                schema["enum"] = new JsonArray(Enum.GetNames(type).Select(name => JsonValue.Create(name)).ToArray<JsonNode>());
            }
            else if (type.TryGetDictionaryValueType(out var valueType))
            {
                schema["type"] = "object";
                schema["additionalProperties"] = GenerateJsonSchema(valueType, rootSchema, options, visiting, rootType);
            }
            else if (type.TryGetCollectionElementType(out var elementType))
            {
                schema["type"] = "array";
                schema["items"] = GenerateJsonSchema(elementType, rootSchema, options, visiting, rootType);
            }
            else
            {
                // Only emit $ref/definitions when an actual recursive type cycle is encountered.
                // Inlining non-recursive nested objects avoids llama.cpp's $ref grammar rule explosion
                // (where exceeding MAX_REPETITION_THRESHOLD silently disables grammar enforcement).
                if (visiting.Contains(type))
                {
                    if (type == rootType)
                    {
                        return new JsonObject { ["$ref"] = "#" };
                    }
                    rootSchema["definitions"] ??= new JsonObject();
                    if (!rootSchema["definitions"]!.AsObject().ContainsKey(type.FullName!))
                    {
                        rootSchema["definitions"]![type.FullName!] = new JsonObject();
                    }
                    return new JsonObject { ["$ref"] = $"#/definitions/{type.FullName}" };
                }

                visiting.Add(type);
                try
                {
                    schema["type"] = "object";

                    var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    var fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    var members = new List<MemberInfo>(properties.Length + fields.Length);
                    members.AddRange(properties);
                    members.AddRange(fields);

                    var memberInfo = new JsonObject();
                    var memberProperties = new JsonArray();

                    foreach (var member in members)
                    {
                        if (IsIgnoredMember(member))
                        {
                            continue;
                        }

                        var memberType = GetMemberType(member);
                        var functionPropertyAttribute = member.GetCustomAttribute<FunctionPropertyAttribute>();
                        var jsonPropertyAttribute = member.GetCustomAttribute<JsonPropertyNameAttribute>();
                        var jsonIgnoreAttribute = member.GetCustomAttribute<JsonIgnoreAttribute>();
                        var propertyName = jsonPropertyAttribute?.Name ?? member.Name;

                        var propertyInfo = GenerateJsonSchema(memberType, rootSchema, options, visiting, rootType);

                        // override properties with values from function property attribute
                        if (functionPropertyAttribute != null)
                        {
                            propertyInfo["description"] = functionPropertyAttribute.Description;

                            if (functionPropertyAttribute.Required)
                            {
                                memberProperties.Add(propertyName);
                            }

                            JsonNode defaultValue = null;

                            if (functionPropertyAttribute.DefaultValue != null)
                            {
                                defaultValue = JsonNode.Parse(JsonSerializer.Serialize(functionPropertyAttribute.DefaultValue, options));
                                propertyInfo["default"] = defaultValue;
                            }

                            if (functionPropertyAttribute.PossibleValues is { Length: > 0 })
                            {
                                var enums = new JsonArray();

                                foreach (var value in functionPropertyAttribute.PossibleValues)
                                {
                                    var @enum = JsonNode.Parse(JsonSerializer.Serialize(value, options));

                                    if (defaultValue == null)
                                    {
                                        enums.Add(@enum);
                                    }
                                    else
                                    {
                                        if (@enum != defaultValue)
                                        {
                                            enums.Add(@enum);
                                        }
                                    }
                                }

                                if (defaultValue != null && !enums.Contains(defaultValue))
                                {
                                    enums.Add(JsonNode.Parse(defaultValue.ToJsonString(options)));
                                }

                                propertyInfo["enum"] = enums;
                            }
                        }
                        else if (jsonIgnoreAttribute != null)
                        {
                            // only add members that are required
                            switch (jsonIgnoreAttribute.Condition)
                            {
                                case JsonIgnoreCondition.Never:
                                case JsonIgnoreCondition.WhenWritingDefault:
                                    memberProperties.Add(propertyName);
                                    break;
                                case JsonIgnoreCondition.Always:
                                case JsonIgnoreCondition.WhenWritingNull:
                                default:
                                    memberProperties.Remove(propertyName);
                                    break;
                            }
                        }
                        else if (Nullable.GetUnderlyingType(memberType) == null)
                        {
                            memberProperties.Add(propertyName);
                        }

                        ApplyMemberAttributes(propertyInfo, member);
                        memberInfo[propertyName] = propertyInfo;
                    }

                    schema["properties"] = memberInfo;

                    if (memberProperties.Count > 0)
                    {
                        schema["required"] = memberProperties;
                    }

                    schema["additionalProperties"] = false;
                }
                finally
                {
                    visiting.Remove(type);
                }

                if (rootSchema["definitions"] is JsonObject defs && defs.ContainsKey(type.FullName!))
                {
                    defs[type.FullName!] = schema;
                    return new JsonObject { ["$ref"] = $"#/definitions/{type.FullName}" };
                }

                return schema;
            }

            return schema;
        }

        private static bool IsIgnoredMember(MemberInfo member)
        {
            var stjIgnore = member.GetCustomAttribute<JsonIgnoreAttribute>();
            if (stjIgnore != null && stjIgnore.Condition == JsonIgnoreCondition.Always)
            {
                return true;
            }

            // Respect Newtonsoft.Json.JsonIgnoreAttribute without coupling OpenAI-DotNet directly to Newtonsoft.
            foreach (var attr in member.GetCustomAttributes(inherit: true))
            {
                if (attr.GetType().FullName == "Newtonsoft.Json.JsonIgnoreAttribute")
                {
                    return true;
                }
            }

            return false;
        }

        private static void ApplyMemberAttributes(JsonObject propertySchema, MemberInfo member)
        {
            // Never attach sibling keywords onto a $ref node.
            if (propertySchema.ContainsKey("$ref"))
            {
                return;
            }

            if (propertySchema["description"] == null)
            {
                var descriptionAttr = member.GetCustomAttribute<DescriptionAttribute>();
                if (descriptionAttr != null && !string.IsNullOrWhiteSpace(descriptionAttr.Description))
                {
                    propertySchema["description"] = descriptionAttr.Description;
                }
            }

            var schemaType = propertySchema["type"]?.GetValue<string>();
            if (schemaType == "array")
            {
                var minLengthAttr = member.GetCustomAttribute<MinLengthAttribute>();
                if (minLengthAttr != null && minLengthAttr.Length >= 0)
                {
                    propertySchema["minItems"] = minLengthAttr.Length;
                }

                var maxLengthAttr = member.GetCustomAttribute<MaxLengthAttribute>();
                if (maxLengthAttr != null && maxLengthAttr.Length >= 0)
                {
                    propertySchema["maxItems"] = maxLengthAttr.Length;
                }
            }
            else if (schemaType is "integer" or "number")
            {
                var rangeAttr = member.GetCustomAttribute<RangeAttribute>();
                if (rangeAttr != null)
                {
                    if (schemaType == "integer")
                    {
                        propertySchema["minimum"] = Convert.ToInt64(rangeAttr.Minimum);
                        propertySchema["maximum"] = Convert.ToInt64(rangeAttr.Maximum);
                    }
                    else
                    {
                        propertySchema["minimum"] = Convert.ToDouble(rangeAttr.Minimum);
                        propertySchema["maximum"] = Convert.ToDouble(rangeAttr.Maximum);
                    }
                }
            }
        }

        private static bool TryGetSimpleTypeSchema(this Type type, out string schemaType)
        {
            switch (type)
            {
                case not null when type == typeof(object):
                    schemaType = "object";
                    return true;
                case not null when type == typeof(bool):
                    schemaType = "boolean";
                    return true;
                case not null when type == typeof(float) ||
                                   type == typeof(double) ||
                                   type == typeof(decimal):
                    schemaType = "number";
                    return true;
                case not null when type == typeof(char) ||
                                   type == typeof(string) ||
                                   type == typeof(Guid) ||
                                   type == typeof(DateTime) ||
                                   type == typeof(DateTimeOffset):
                    schemaType = "string";
                    return true;
                case not null when type == typeof(int) ||
                                   type == typeof(long) ||
                                   type == typeof(uint) ||
                                   type == typeof(byte) ||
                                   type == typeof(sbyte) ||
                                   type == typeof(ulong) ||
                                   type == typeof(short) ||
                                   type == typeof(ushort):
                    schemaType = "integer";
                    return true;
                default:
                    schemaType = null;
                    return false;
            }
        }

        private static bool TryGetDictionaryValueType(this Type type, out Type valueType)
        {
            valueType = null;

            if (!type.IsGenericType) { return false; }

            var genericTypeDefinition = type.GetGenericTypeDefinition();

            if (genericTypeDefinition == typeof(Dictionary<,>) ||
                genericTypeDefinition == typeof(IDictionary<,>) ||
                genericTypeDefinition == typeof(IReadOnlyDictionary<,>))
            {
                return InternalTryGetDictionaryValueType(type, out valueType);
            }

            // Check implemented interfaces for dictionary types
            foreach (var @interface in type.GetInterfaces())
            {
                if (!@interface.IsGenericType) { continue; }

                var interfaceTypeDefinition = @interface.GetGenericTypeDefinition();

                if (interfaceTypeDefinition == typeof(IDictionary<,>) ||
                    interfaceTypeDefinition == typeof(IReadOnlyDictionary<,>))
                {
                    return InternalTryGetDictionaryValueType(@interface, out valueType);
                }
            }

            return false;

            bool InternalTryGetDictionaryValueType(Type dictType, out Type dictValueType)
            {
                dictValueType = null;
                var genericArgs = dictType.GetGenericArguments();

                // The key type is not string, which cannot be represented in JSON object property names
                if (genericArgs[0] != typeof(string))
                {
                    throw new InvalidOperationException($"Cannot generate schema for dictionary type '{dictType.FullName}' with non-string key type.");
                }

                dictValueType = genericArgs[1].UnwrapNullableType();
                return true;
            }
        }

        private static readonly Type[] arrayTypes =
        [
            typeof(IEnumerable<>),
            typeof(ICollection<>),
            typeof(IReadOnlyCollection<>),
            typeof(List<>),
            typeof(IList<>),
            typeof(IReadOnlyList<>),
            typeof(HashSet<>),
            typeof(ISet<>),
            typeof(IReadOnlySet<>)
        ];

        private static bool TryGetCollectionElementType(this Type type, out Type elementType)
        {
            elementType = null;

            if (type.IsArray)
            {
                elementType = type.GetElementType();
                return true;
            }

            if (!type.IsGenericType) { return false; }

            var genericTypeDefinition = type.GetGenericTypeDefinition();

            if (!arrayTypes.Contains(genericTypeDefinition)) { return false; }

            elementType = type.GetGenericArguments()[0].UnwrapNullableType();
            return true;
        }

        private static Type UnwrapNullableType(this Type type)
            => Nullable.GetUnderlyingType(type) ?? type;

        private static Type GetMemberType(MemberInfo member)
            => member switch
            {
                FieldInfo fieldInfo => fieldInfo.FieldType,
                PropertyInfo propertyInfo => propertyInfo.PropertyType,
                _ => throw new ArgumentException($"{nameof(MemberInfo)} must be of type {nameof(FieldInfo)}, {nameof(PropertyInfo)}", nameof(member))
            };
    }
}
