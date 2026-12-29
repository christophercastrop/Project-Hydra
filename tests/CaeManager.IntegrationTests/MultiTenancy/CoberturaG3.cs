using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using FluentAssertions;
using MediatR;

namespace CaeManager.IntegrationTests.MultiTenancy;

internal static class CoberturaG3
{
    // Mismo perímetro que AreaDelEncargoPorTipoTests. Un flujo no hereda de IBaseRequest.
    private static readonly string[] Ensamblados =
    [
        "CaeManager.Application", "CaeManager.Domain", "CaeManager.Infrastructure",
        "CaeManager.Migrations.PostgreSQL", "CaeManager.Web"
    ];

    private static bool EsPeticion(Type tipo) =>
        !tipo.IsAbstract && !tipo.IsInterface &&
        (typeof(IBaseRequest).IsAssignableFrom(tipo) ||
         tipo.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IStreamRequest<>)));

    internal static void Verificar(IReadOnlySet<Type> verificadas)
    {
        var peticiones = Ensamblados.SelectMany(n => Assembly.Load(n).GetTypes()).Where(EsPeticion).ToHashSet();
        VerificarParticion(peticiones, verificadas, LeerExcepciones());
    }

    internal static void VerificarParticion(
        IReadOnlySet<Type> peticiones, IReadOnlySet<Type> verificadas, IReadOnlySet<string> huellas)
    {
        peticiones.Should().NotBeEmpty();
        verificadas.Should().NotBeEmpty("el inventario por sí solo no prueba aislamiento");

        // Como antes, solo se admiten excepciones de Application. Un homónimo de otro ensamblado
        // necesita su propia prueba. La comparación de cobertura sigue siendo por identidad de Type.
        var candidatas = peticiones.Where(t => t.Assembly == typeof(ICommandBase).Assembly)
            .ToDictionary(t => Huella(t.FullName!), StringComparer.Ordinal);
        var excepciones = candidatas.Where(par => huellas.Contains(par.Key)).Select(par => par.Value).ToHashSet();
        var faltan = peticiones.Except(verificadas).Except(excepciones).Select(t => t.FullName).Order().ToArray();
        faltan.Should().BeEmpty("cada petición necesita un control positivo y una negativa en ambos sentidos");
        verificadas.Except(peticiones).Should().BeEmpty("solo se cuentan peticiones reales de producción");
        huellas.Except(candidatas.Keys).Should().BeEmpty("hay que retirar las excepciones obsoletas");
        excepciones.Intersect(verificadas).Should().BeEmpty("al automatizar una petición hay que retirar su excepción");
    }

    private static string Huella(string texto) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(texto)));

    internal static HashSet<string> LeerExcepciones()
    {
        using var recurso = typeof(CoberturaG3).Assembly.GetManifestResourceStream("ExcepcionesAislamientoG3")
            ?? throw new InvalidOperationException("Falta el registro de excepciones de aislamiento.");
        using var lector = new StreamReader(recurso, Encoding.UTF8);
        return ValidarRegistro(lector.ReadToEnd().ReplaceLineEndings("\n"));
    }

    internal static HashSet<string> ValidarRegistro(string texto)
    {
        var huellas = new HashSet<string>(StringComparer.Ordinal);
        using var lector = new StringReader(texto);
        while (lector.ReadLine() is { } linea)
        {
            (linea.Length == 64 && linea.All(char.IsAsciiHexDigitUpper)).Should().BeTrue(
                "el recurso público solo admite huellas SHA-256 en mayúsculas");
            huellas.Add(linea).Should().BeTrue("cada huella solo puede aparecer una vez");
        }

        // Al retirar entradas se reduce el límite y se fija la nueva huella del registro completo.
        // Sustituir una excepción por otra con el mismo número de entradas también debe fallar.
        huellas.Count.Should().BeLessThanOrEqualTo(627);
        Huella(texto).Should().Be("59343B37B750B7AF2803B8792860ADE0542096F452C1A52B51C846A88727C151",
            "el registro solo admite retiradas revisadas");
        return huellas;
    }
}
