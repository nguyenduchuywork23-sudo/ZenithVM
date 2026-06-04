using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

namespace ZenithVM.VM.Execution
{
    internal sealed class VmTokenResolver
    {
        private enum MemberKind : byte
        {
            Method = 0,
            Field = 1,
            Type = 2
        }

        private static readonly ConcurrentDictionary<ResolutionKey, MethodBase> s_methodCache =
            new ConcurrentDictionary<ResolutionKey, MethodBase>();

        private static readonly ConcurrentDictionary<ResolutionKey, FieldInfo> s_fieldCache =
            new ConcurrentDictionary<ResolutionKey, FieldInfo>();

        private static readonly ConcurrentDictionary<ResolutionKey, Type> s_typeCache =
            new ConcurrentDictionary<ResolutionKey, Type>();

        private readonly Module _module;

        public VmTokenResolver(Module module)
        {
            _module = module ?? throw new ArgumentNullException(nameof(module));
        }

        public MethodBase ResolveMethod(int metadataToken, Type[]? genericTypeContext, Type[]? genericMethodContext)
        {
            ResolutionKey key = ResolutionKey.Create(MemberKind.Method, _module, metadataToken, genericTypeContext, genericMethodContext);
            return s_methodCache.GetOrAdd(key, static resolutionKey => ResolveMethodCore(resolutionKey));
        }

        public FieldInfo ResolveField(int metadataToken, Type[]? genericTypeContext, Type[]? genericMethodContext)
        {
            ResolutionKey key = ResolutionKey.Create(MemberKind.Field, _module, metadataToken, genericTypeContext, genericMethodContext);
            return s_fieldCache.GetOrAdd(key, static resolutionKey => ResolveFieldCore(resolutionKey));
        }

        public Type ResolveType(int metadataToken, Type[]? genericTypeContext, Type[]? genericMethodContext)
        {
            ResolutionKey key = ResolutionKey.Create(MemberKind.Type, _module, metadataToken, genericTypeContext, genericMethodContext);
            return s_typeCache.GetOrAdd(key, static resolutionKey => ResolveTypeCore(resolutionKey));
        }

        public object ResolveTokenHandle(int metadataToken, Type[]? genericTypeContext, Type[]? genericMethodContext)
        {
            try
            {
                return ResolveType(metadataToken, genericTypeContext, genericMethodContext).TypeHandle;
            }
            catch
            {
                // Fall through.
            }

            try
            {
                return ResolveField(metadataToken, genericTypeContext, genericMethodContext).FieldHandle;
            }
            catch
            {
                // Fall through.
            }

            return ResolveMethod(metadataToken, genericTypeContext, genericMethodContext).MethodHandle;
        }

        private static MethodBase ResolveMethodCore(ResolutionKey key)
        {
            MethodBase? resolved = TryResolveWithContext(
                () => key.Module.ResolveMethod(key.MetadataToken, key.GenericTypeContext, key.GenericMethodContext),
                () => key.Module.ResolveMethod(key.MetadataToken));

            if (resolved == null)
                throw new InvalidOperationException($"Cannot resolve method token 0x{key.MetadataToken:X8}.");

            return resolved;
        }

        private static FieldInfo ResolveFieldCore(ResolutionKey key)
        {
            FieldInfo? resolved = TryResolveWithContext(
                () => key.Module.ResolveField(key.MetadataToken, key.GenericTypeContext, key.GenericMethodContext),
                () => key.Module.ResolveField(key.MetadataToken));

            if (resolved == null)
                throw new InvalidOperationException($"Cannot resolve field token 0x{key.MetadataToken:X8}.");

            return resolved;
        }

        private static Type ResolveTypeCore(ResolutionKey key)
        {
            Type? resolved = TryResolveWithContext(
                () => key.Module.ResolveType(key.MetadataToken, key.GenericTypeContext, key.GenericMethodContext),
                () => key.Module.ResolveType(key.MetadataToken));

            if (resolved == null)
                throw new InvalidOperationException($"Cannot resolve type token 0x{key.MetadataToken:X8}.");

            return resolved;
        }

        private static T? TryResolveWithContext<T>(Func<T?> contextualResolve, Func<T?> fallbackResolve)
            where T : class
        {
            try
            {
                T? contextual = contextualResolve();
                if (contextual != null)
                    return contextual;
            }
            catch (ArgumentException)
            {
                // Fall back to contextless resolution below.
            }
            catch (NotSupportedException)
            {
                // Fall back to contextless resolution below.
            }

            return fallbackResolve();
        }

        private readonly struct ResolutionKey : IEquatable<ResolutionKey>
        {
            public ResolutionKey(
                MemberKind memberKind,
                Module module,
                Guid moduleVersionId,
                int metadataToken,
                Type[]? genericTypeContext,
                Type[]? genericMethodContext,
                string genericTypeKey,
                string genericMethodKey)
            {
                MemberKind = memberKind;
                Module = module;
                ModuleVersionId = moduleVersionId;
                MetadataToken = metadataToken;
                GenericTypeContext = genericTypeContext;
                GenericMethodContext = genericMethodContext;
                GenericTypeKey = genericTypeKey;
                GenericMethodKey = genericMethodKey;
            }

            public MemberKind MemberKind { get; }
            public Module Module { get; }
            public Guid ModuleVersionId { get; }
            public int MetadataToken { get; }
            public Type[]? GenericTypeContext { get; }
            public Type[]? GenericMethodContext { get; }
            public string GenericTypeKey { get; }
            public string GenericMethodKey { get; }

            public static ResolutionKey Create(
                MemberKind memberKind,
                Module module,
                int metadataToken,
                Type[]? genericTypeContext,
                Type[]? genericMethodContext)
            {
                Type[]? normalizedTypeContext = NormalizeContext(genericTypeContext);
                Type[]? normalizedMethodContext = NormalizeContext(genericMethodContext);
                return new ResolutionKey(
                    memberKind,
                    module,
                    module.ModuleVersionId,
                    metadataToken,
                    normalizedTypeContext,
                    normalizedMethodContext,
                    BuildContextKey(normalizedTypeContext),
                    BuildContextKey(normalizedMethodContext));
            }

            public bool Equals(ResolutionKey other)
            {
                return MemberKind == other.MemberKind
                    && ModuleVersionId.Equals(other.ModuleVersionId)
                    && MetadataToken == other.MetadataToken
                    && string.Equals(GenericTypeKey, other.GenericTypeKey, StringComparison.Ordinal)
                    && string.Equals(GenericMethodKey, other.GenericMethodKey, StringComparison.Ordinal);
            }

            public override bool Equals(object? obj)
            {
                return obj is ResolutionKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = (int)MemberKind;
                    hash = (hash * 397) ^ ModuleVersionId.GetHashCode();
                    hash = (hash * 397) ^ MetadataToken;
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(GenericTypeKey);
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(GenericMethodKey);
                    return hash;
                }
            }

            private static Type[]? NormalizeContext(Type[]? context)
            {
                if (context == null || context.Length == 0)
                    return null;

                var normalized = new List<Type>(context.Length);
                for (int i = 0; i < context.Length; i++)
                {
                    Type? type = context[i];
                    if (type == null)
                        continue;

                    normalized.Add(type);
                }

                return normalized.Count == 0 ? null : normalized.ToArray();
            }

            private static string BuildContextKey(Type[]? context)
            {
                if (context == null || context.Length == 0)
                    return string.Empty;

                var builder = new StringBuilder();
                for (int i = 0; i < context.Length; i++)
                {
                    if (i > 0)
                        builder.Append('|');

                    builder.Append(BuildTypeKey(context[i]));
                }

                return builder.ToString();
            }

            private static string BuildTypeKey(Type type)
            {
                if (type.IsGenericParameter)
                {
                    string owner = type.DeclaringMethod != null
                        ? $"{type.DeclaringMethod.Module.ModuleVersionId:N}:M:{type.DeclaringMethod.MetadataToken:X8}"
                        : $"{type.DeclaringType?.Module.ModuleVersionId:N}:T:{type.DeclaringType?.MetadataToken:X8}";

                    return $"{(type.DeclaringMethod != null ? "!!" : "!")}{type.GenericParameterPosition}@{owner}";
                }

                if (type.IsByRef)
                    return BuildTypeKey(type.GetElementType()!) + "&";

                if (type.IsPointer)
                    return BuildTypeKey(type.GetElementType()!) + "*";

                if (type.IsArray)
                    return $"{BuildTypeKey(type.GetElementType()!)}[{new string(',', type.GetArrayRank() - 1)}]";

                if (type.IsGenericType)
                {
                    Type genericDefinition = type.GetGenericTypeDefinition();
                    Type[] arguments = type.GetGenericArguments();
                    var builder = new StringBuilder();
                    builder.Append(BuildNonGenericTypeKey(genericDefinition));
                    builder.Append('<');
                    for (int i = 0; i < arguments.Length; i++)
                    {
                        if (i > 0)
                            builder.Append(',');

                        builder.Append(BuildTypeKey(arguments[i]));
                    }

                    builder.Append('>');
                    return builder.ToString();
                }

                return BuildNonGenericTypeKey(type);
            }

            private static string BuildNonGenericTypeKey(Type type)
            {
                string moduleKey = type.Module.ModuleVersionId.ToString("N");
                string typeName = type.FullName ?? type.AssemblyQualifiedName ?? type.Name;
                return moduleKey + ":" + typeName;
            }
        }
    }
}
