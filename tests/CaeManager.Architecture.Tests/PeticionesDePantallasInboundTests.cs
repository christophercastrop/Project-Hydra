using System.Reflection;
using CaeManager.Application.Centros.Queries.ObtenerCentroPorId;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma.Queries.ObtenerIdentidadPlataforma;
using CaeManager.Application.Tenants.Commands.MarcarParticipanteTec;
using CaeManager.Application.Tenants.Queries.ObtenerTenantObjetivoSesion;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Usuarios.Queries.ObtenerCuentaUsuario;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Architecture.Tests;

public class PeticionesDePantallasInboundTests
{
    private static readonly Dictionary<(Type Tipo, string Fichero), string> Excepciones = new()
    {
        [(typeof(ObtenerTiposDocumentoQuery), "Plantillas/Servicios/ResolutorPlantillasRequisitos.cs")] =
            "El catálogo y su variante para altas no dependen de la cartera de Centros.",
        [(typeof(ObtenerCuentaUsuarioQuery), "ControlAcceso/Pages/AsignarCentrosControlAcceso.razor")] =
            "La consulta comprueba la autoridad sobre la cuenta y su pertenencia al Tenant activo.",
        [(typeof(ObtenerIdentidadPlataformaQuery), "Plataforma/Pages/AltaTenantTce.razor.cs")] =
            "La identidad del Actor de Plataforma TALVEG decide si hay Sesión Privilegiada.",
        [(typeof(ObtenerTenantObjetivoSesionQuery), "Plataforma/Pages/AltaTenantTce.razor.cs")] =
            "Solo se pide en Aprovisionamiento sin Usuario simulado.",
        [(typeof(ObtenerIdentidadPlataformaQuery), "Plataforma/Pages/AcreditarTenantTec.razor.cs")] =
            "La identidad del Actor de Plataforma TALVEG decide si hay Sesión Privilegiada.",
        [(typeof(ObtenerTenantObjetivoSesionQuery), "Plataforma/Pages/AcreditarTenantTec.razor.cs")] =
            "Solo se pide en Aprovisionamiento sin Usuario simulado.",
        [(typeof(MarcarTenantComoParticipanteTecCommand), "Plataforma/Pages/AcreditarTenantTec.razor.cs")] =
            "El comando acredita el CIF del Tenant propietario y comprueba la autoridad de Aprovisionamiento."
    };

    private const string Carpeta = "src/CaeManager.Web/Features/Inbound/";

    private static readonly string[] Ensamblados =
    [
        "CaeManager.Application",
        "CaeManager.Domain",
        "CaeManager.Infrastructure",
        "CaeManager.Migrations.PostgreSQL",
        "CaeManager.Web"
    ];

    private static readonly ILookup<string, Type> Externas = Ensamblados.SelectMany(n => Assembly.Load(n).GetTypes())
        .Where(t => !t.IsAbstract && !AmbitoPeticionInbound.EsDeInbound(t))
        .Where(t => typeof(IBaseRequest).IsAssignableFrom(t)
            || t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IStreamRequest<>)))
        .ToLookup(t => t.Name.Split('`')[0], StringComparer.Ordinal);

    // Se buscan identificadores completos en cada fichero, incluso en un alias local, un parámetro o un nombre
    // cualificado. No se resuelven alias heredados de _Imports.razor o de global usings ni se rastrean
    // peticiones enviadas desde fuera de Features/Inbound.
    private static IEnumerable<Type> Prohibidas(string fichero, AnalisisDeFichero analisis) =>
        analisis.Palabras.Keys.SelectMany(nombre => Externas[nombre])
            .Where(tipo => !Excepciones.Keys.Any(e => e.Tipo == tipo && fichero == Carpeta + e.Fichero));

    private static IEnumerable<string> Ficheros() => FuentesDeSrc.Analisis.Keys
        .Where(f => f.StartsWith(Carpeta, StringComparison.Ordinal) && Path.GetExtension(f) is ".cs" or ".razor");

    [Fact]
    public void Las_pantallas_Inbound_solo_referencian_peticiones_Inbound_o_excepciones_justificadas()
    {
        var ficheros = Ficheros().ToList();
        ficheros.Should().NotBeEmpty();
        ficheros.Should().Contain(f => f.EndsWith(".cs", StringComparison.Ordinal));
        ficheros.Should().Contain(f => f.EndsWith(".razor", StringComparison.Ordinal));
        Excepciones.Values.Should().OnlyContain(motivo => !string.IsNullOrWhiteSpace(motivo));

        ficheros.SelectMany(f => Prohibidas(f, FuentesDeSrc.Analisis[f]).Select(t => $"{f} → {t.FullName}"))
            .Should().BeEmpty("fuera de una petición Inbound el papel Inbound pierde el ámbito de datos");
    }

    [Fact]
    public void Detecta_una_peticion_externa_aunque_Send_use_un_alias_local()
    {
        var peticion = typeof(ObtenerCentrosParaSelectorQuery);
        var codigo = $"""
            using Selector = {peticion.FullName};
            await Mediator.Send(new Selector());
            """;

        Prohibidas(Carpeta + "Plantillas/Servicios/ResolutorPlantillasRequisitos.cs", FuentesDeSrc.AnalizarCSharp(codigo))
            .Should().Equal([peticion]);
    }

    [Theory]
    [InlineData("AltaContratoAccesoDrawer.razor", typeof(ObtenerCentrosParaSelectorQuery))]
    [InlineData("FichaCentroInbound.razor.cs", typeof(ObtenerCentroPorIdQuery))]
    [InlineData("ResolutorPlantillasRequisitos.cs", typeof(ObtenerCentrosParaSelectorQuery))]
    [InlineData("AsignarCentrosControlAcceso.razor", typeof(ObtenerCentrosParaSelectorQuery))]
    [InlineData("DialogoVincularContrato.razor", typeof(ObtenerCentrosParaSelectorQuery))]
    public void Detecta_el_retorno_de_cada_lectura_sin_ambito(string fichero, Type peticion)
    {
        var ruta = Ficheros().Single(f => Path.GetFileName(f) == fichero);
        var codigo = $"await Mediator.Send(new {peticion.FullName}());";
        var analisis = ruta.EndsWith(".razor", StringComparison.Ordinal)
            ? FuentesDeSrc.AnalizarRazor(codigo)
            : FuentesDeSrc.AnalizarCSharp(codigo);
        Prohibidas(ruta, analisis).Should().Equal([peticion]);
    }
}
