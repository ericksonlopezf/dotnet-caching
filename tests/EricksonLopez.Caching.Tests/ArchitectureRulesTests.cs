// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Caching.Tests;

public sealed class ArchitectureRulesTests
{
    private const BindingFlags AllDeclaredFlags =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Assembly CachingAssembly = typeof(ICacheProvider).Assembly;

    [Fact]
    public void CoreCaching_ShouldNotDependOn_StackExchangeRedis()
    {
        var violations = FindForbiddenDependencies(CachingAssembly, "StackExchange.Redis");

        violations.Should().BeEmpty();
    }

    [Fact]
    public void CoreCaching_ShouldNotDependOn_CachingRedis()
    {
        var violations = FindForbiddenDependencies(CachingAssembly, "EricksonLopez.Caching.Redis");

        violations.Should().BeEmpty();
    }

    [Fact]
    public void AllInterfaces_ShouldStartWithI_AndResideInCorrectNamespace()
    {
        var interfaces = CachingAssembly.GetTypes()
            .Where(t => t.IsInterface)
            .ToList();

        interfaces.Should().NotBeEmpty();

        var violations = interfaces
            .Where(t => !t.Name.StartsWith('I') || !ResidesInNamespace(t, "EricksonLopez.Caching"))
            .Select(t => t.FullName ?? t.Name)
            .ToList();

        violations.Should().BeEmpty();
    }

    [Fact]
    public void Classes_ShouldBeSealed_ExceptExplicitlyDesignedForInheritance()
    {
        // CacheEntryOptions is intentionally open for extension by HybridCacheEntryOptions
        var allowedUnsealed = new[]
        {
            typeof(CacheEntryOptions).FullName
        };

        var types = CachingAssembly.GetTypes()
            .Where(t => t.IsClass &&
                        !t.IsAbstract &&
                        !t.Name.EndsWith("Attribute", StringComparison.Ordinal) &&
                        !t.IsSealed &&
                        !allowedUnsealed.Contains(t.FullName) &&
                        !t.Name.StartsWith('<'))
            .ToList();

        types.Should().BeEmpty();
    }

    [Fact]
    public void CacheProviders_ShouldImplement_ICacheProvider()
    {
        var providerClasses = CachingAssembly.GetTypes()
            .Where(t => t.IsClass && t.Name.EndsWith("CacheProvider", StringComparison.Ordinal))
            .ToList();

        providerClasses.Should().NotBeEmpty();

        var nonCompliant = providerClasses
            .Where(t => !typeof(ICacheProvider).IsAssignableFrom(t))
            .Select(t => t.FullName ?? t.Name)
            .ToList();

        nonCompliant.Should().BeEmpty();
    }

    [Fact]
    public void PublicTypes_ShouldResideIn_RootNamespace()
    {
        var publicTypes = CachingAssembly.GetTypes()
            .Where(t => t.IsPublic || t.IsNestedPublic)
            .ToList();

        publicTypes.Should().NotBeEmpty();

        var violations = publicTypes
            .Where(t => !ResidesInNamespace(t, "EricksonLopez.Caching"))
            .Select(t => t.FullName ?? t.Name)
            .ToList();

        violations.Should().BeEmpty();
    }

    private static bool ResidesInNamespace(Type type, string expectedNamespace) =>
        type.Namespace is not null &&
        (string.Equals(type.Namespace, expectedNamespace, StringComparison.Ordinal) ||
         type.Namespace.StartsWith(expectedNamespace + ".", StringComparison.Ordinal));

    private static bool MatchesPrefix(string? value, string prefix) =>
        !string.IsNullOrEmpty(value) &&
        (string.Equals(value, prefix, StringComparison.Ordinal) ||
         value.StartsWith(prefix + ".", StringComparison.Ordinal));

    private static List<string> FindForbiddenDependencies(Assembly assembly, params string[] forbiddenPrefixes)
    {
        var violations = new HashSet<string>(StringComparer.Ordinal);

        foreach (var referencedAssembly in assembly.GetReferencedAssemblies())
        {
            foreach (var forbidden in forbiddenPrefixes)
            {
                if (MatchesPrefix(referencedAssembly.Name, forbidden))
                {
                    violations.Add($"AssemblyRef:{referencedAssembly.Name}");
                }
            }
        }

        foreach (var sourceType in assembly.GetTypes())
        {
            var visited = new HashSet<Type>();
            InspectTypeReferences(assembly, sourceType, sourceType, forbiddenPrefixes, visited, violations);
        }

        return [.. violations];
    }

    private static void InspectTypeReferences(
        Assembly owningAssembly,
        Type ownerType,
        Type? candidate,
        string[] forbiddenPrefixes,
        HashSet<Type> visited,
        HashSet<string> violations)
    {
        if (candidate is null)
        {
            return;
        }

        while (candidate.HasElementType)
        {
            candidate = candidate.GetElementType()!;
        }

        if (candidate.IsGenericParameter)
        {
            if (!visited.Add(candidate))
            {
                return;
            }

            foreach (var constraint in candidate.GetGenericParameterConstraints())
            {
                InspectTypeReferences(owningAssembly, ownerType, constraint, forbiddenPrefixes, visited, violations);
            }

            return;
        }

        if (!visited.Add(candidate))
        {
            return;
        }

        if (candidate.IsGenericType)
        {
            foreach (var genericArg in candidate.GetGenericArguments())
            {
                InspectTypeReferences(owningAssembly, ownerType, genericArg, forbiddenPrefixes, visited, violations);
            }
        }

        if (candidate.Assembly != owningAssembly)
        {
            var assemblyName = candidate.Assembly.GetName().Name;
            foreach (var forbidden in forbiddenPrefixes)
            {
                if (MatchesPrefix(candidate.Namespace, forbidden) || MatchesPrefix(assemblyName, forbidden))
                {
                    violations.Add($"{ownerType.FullName} -> {candidate.FullName} ({assemblyName})");
                }
            }

            return;
        }

        InspectTypeReferences(owningAssembly, ownerType, candidate.BaseType, forbiddenPrefixes, visited, violations);

        foreach (var iface in candidate.GetInterfaces())
        {
            InspectTypeReferences(owningAssembly, ownerType, iface, forbiddenPrefixes, visited, violations);
        }

        InspectCustomAttributes(owningAssembly, ownerType, CustomAttributeData.GetCustomAttributes(candidate), forbiddenPrefixes, visited, violations);

        foreach (var field in candidate.GetFields(AllDeclaredFlags))
        {
            InspectTypeReferences(owningAssembly, ownerType, field.FieldType, forbiddenPrefixes, visited, violations);
            InspectCustomAttributes(owningAssembly, ownerType, CustomAttributeData.GetCustomAttributes(field), forbiddenPrefixes, visited, violations);
        }

        foreach (var property in candidate.GetProperties(AllDeclaredFlags))
        {
            InspectTypeReferences(owningAssembly, ownerType, property.PropertyType, forbiddenPrefixes, visited, violations);
            InspectCustomAttributes(owningAssembly, ownerType, CustomAttributeData.GetCustomAttributes(property), forbiddenPrefixes, visited, violations);
            foreach (var indexParam in property.GetIndexParameters())
            {
                InspectParameter(owningAssembly, ownerType, indexParam, forbiddenPrefixes, visited, violations);
            }
        }

        foreach (var evt in candidate.GetEvents(AllDeclaredFlags))
        {
            InspectTypeReferences(owningAssembly, ownerType, evt.EventHandlerType, forbiddenPrefixes, visited, violations);
            InspectCustomAttributes(owningAssembly, ownerType, CustomAttributeData.GetCustomAttributes(evt), forbiddenPrefixes, visited, violations);
        }

        foreach (var ctor in candidate.GetConstructors(AllDeclaredFlags))
        {
            InspectMethodBase(owningAssembly, ownerType, ctor, forbiddenPrefixes, visited, violations);
        }

        foreach (var method in candidate.GetMethods(AllDeclaredFlags))
        {
            InspectTypeReferences(owningAssembly, ownerType, method.ReturnType, forbiddenPrefixes, visited, violations);
            InspectParameter(owningAssembly, ownerType, method.ReturnParameter, forbiddenPrefixes, visited, violations);
            if (method.IsGenericMethodDefinition)
            {
                foreach (var genericArg in method.GetGenericArguments())
                {
                    InspectTypeReferences(owningAssembly, ownerType, genericArg, forbiddenPrefixes, visited, violations);
                }
            }

            InspectMethodBase(owningAssembly, ownerType, method, forbiddenPrefixes, visited, violations);
        }
    }

    private static void InspectMethodBase(
        Assembly owningAssembly,
        Type ownerType,
        MethodBase methodBase,
        string[] forbiddenPrefixes,
        HashSet<Type> visited,
        HashSet<string> violations)
    {
        InspectCustomAttributes(owningAssembly, ownerType, CustomAttributeData.GetCustomAttributes(methodBase), forbiddenPrefixes, visited, violations);

        foreach (var parameter in methodBase.GetParameters())
        {
            InspectParameter(owningAssembly, ownerType, parameter, forbiddenPrefixes, visited, violations);
        }

        MethodBody? body = null;
        try
        {
            body = methodBase.GetMethodBody();
        }
        catch (InvalidOperationException)
        {
            // Abstract or runtime-implemented methods may not expose an IL method body.
        }

        if (body is not null)
        {
            foreach (var local in body.LocalVariables)
            {
                InspectTypeReferences(owningAssembly, ownerType, local.LocalType, forbiddenPrefixes, visited, violations);
            }
        }
    }

    private static void InspectParameter(
        Assembly owningAssembly,
        Type ownerType,
        ParameterInfo parameter,
        string[] forbiddenPrefixes,
        HashSet<Type> visited,
        HashSet<string> violations)
    {
        InspectTypeReferences(owningAssembly, ownerType, parameter.ParameterType, forbiddenPrefixes, visited, violations);
        InspectCustomAttributes(owningAssembly, ownerType, CustomAttributeData.GetCustomAttributes(parameter), forbiddenPrefixes, visited, violations);
    }

    private static void InspectCustomAttributes(
        Assembly owningAssembly,
        Type ownerType,
        IList<CustomAttributeData> attributes,
        string[] forbiddenPrefixes,
        HashSet<Type> visited,
        HashSet<string> violations)
    {
        foreach (var attribute in attributes)
        {
            InspectTypeReferences(owningAssembly, ownerType, attribute.AttributeType, forbiddenPrefixes, visited, violations);
            foreach (var ctorArg in attribute.ConstructorArguments)
            {
                InspectAttributeArgument(owningAssembly, ownerType, ctorArg, forbiddenPrefixes, visited, violations);
            }

            foreach (var namedArg in attribute.NamedArguments)
            {
                InspectAttributeArgument(owningAssembly, ownerType, namedArg.TypedValue, forbiddenPrefixes, visited, violations);
            }
        }
    }

    private static void InspectAttributeArgument(
        Assembly owningAssembly,
        Type ownerType,
        CustomAttributeTypedArgument argument,
        string[] forbiddenPrefixes,
        HashSet<Type> visited,
        HashSet<string> violations)
    {
        InspectTypeReferences(owningAssembly, ownerType, argument.ArgumentType, forbiddenPrefixes, visited, violations);
        if (argument.Value is Type typeValue)
        {
            InspectTypeReferences(owningAssembly, ownerType, typeValue, forbiddenPrefixes, visited, violations);
        }
        else if (argument.Value is IReadOnlyCollection<CustomAttributeTypedArgument> nestedArgs)
        {
            foreach (var nested in nestedArgs)
            {
                InspectAttributeArgument(owningAssembly, ownerType, nested, forbiddenPrefixes, visited, violations);
            }
        }
    }
}
