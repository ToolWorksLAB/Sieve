using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Sieve.Services
{
    /// <summary>
    /// Finds the names of the images a plugin gives Grasshopper as its icon. The code is read, never run.
    /// </summary>
    internal sealed class PluginIconCode
    {
        private const int MaximumDepth = 3;
        private static readonly Dictionary<short, OperandType> Operands = typeof(OpCodes).GetFields()
            .Select(field => field.GetValue(null))
            .OfType<OpCode>()
            .GroupBy(code => code.Value)
            .ToDictionary(codes => codes.Key, codes => codes.First().OperandType);

        private readonly PEReader _file;
        private readonly MetadataReader _metadata;

        public PluginIconCode(PEReader file, MetadataReader metadata)
        {
            _file = file;
            _metadata = metadata;
        }

        /// <summary>Resource names, best first: the plugin's own icon, then the icon of its ribbon tab.</summary>
        public IEnumerable<string> ResourceNames()
        {
            return Overrides("GH_AssemblyInfo", "get_Icon")
                .Concat(Overrides("GH_AssemblyInfo", "get_AssemblyIcon"))
                .SelectMany(method => NamesIn(method, 0))
                .Concat(Overrides("GH_AssemblyPriority", "PriorityLoad").SelectMany(TabIconNames));
        }

        private IEnumerable<MethodDefinitionHandle> Overrides(string baseType, string method)
        {
            return _metadata.TypeDefinitions
                .Select(_metadata.GetTypeDefinition)
                .Where(type => type.BaseType.Kind == HandleKind.TypeReference &&
                    _metadata.StringComparer.Equals(_metadata.GetTypeReference((TypeReferenceHandle)type.BaseType).Name, baseType))
                .SelectMany(type => type.GetMethods())
                .Where(handle => _metadata.StringComparer.Equals(_metadata.GetMethodDefinition(handle).Name, method));
        }

        private List<string> NamesIn(MethodDefinitionHandle method, int depth)
        {
            var names = new List<string>();
            foreach (var (text, call) in Read(method))
            {
                if (text != null)
                    names.Add(text);
                else if (depth < MaximumDepth && call.Kind == HandleKind.MethodDefinition)
                    names.AddRange(NamesIn((MethodDefinitionHandle)call, depth + 1));
            }
            return names;
        }

        private IEnumerable<string> TabIconNames(MethodDefinitionHandle method)
        {
            var recent = new List<string>();
            foreach (var (text, call) in Read(method))
            {
                if (text != null)
                    recent.Add(text);
                else if (call.Kind == HandleKind.MethodDefinition)
                    recent.AddRange(NamesIn((MethodDefinitionHandle)call, 1));
                else if (call.Kind == HandleKind.MemberReference &&
                    _metadata.StringComparer.Equals(_metadata.GetMemberReference((MemberReferenceHandle)call).Name, "AddCategoryIcon"))
                    return Enumerable.Reverse(recent);
            }
            return Array.Empty<string>();
        }

        /// <summary>The strings and calls in a method, in order.</summary>
        private List<(string Text, EntityHandle Call)> Read(MethodDefinitionHandle handle)
        {
            var found = new List<(string, EntityHandle)>();
            var address = _metadata.GetMethodDefinition(handle).RelativeVirtualAddress;
            if (address == 0)
                return found;

            var code = _file.GetMethodBody(address).GetILReader();
            while (code.RemainingBytes > 0)
            {
                short value = code.ReadByte();
                if (value == 0xFE)
                    value = unchecked((short)(0xFE00 | code.ReadByte()));
                if (!Operands.TryGetValue(value, out var operand))
                    return found;

                switch (operand)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        code.Offset += 1;
                        break;
                    case OperandType.InlineVar:
                        code.Offset += 2;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        code.Offset += 8;
                        break;
                    case OperandType.InlineSwitch:
                        code.Offset += checked(code.ReadInt32() * 4);
                        break;
                    case OperandType.InlineString:
                        found.Add((_metadata.GetUserString((UserStringHandle)MetadataTokens.Handle(code.ReadInt32())), default));
                        break;
                    case OperandType.InlineMethod:
                        found.Add((null, MetadataTokens.EntityHandle(code.ReadInt32())));
                        break;
                    default:
                        code.Offset += 4;
                        break;
                }
            }
            return found;
        }
    }
}
