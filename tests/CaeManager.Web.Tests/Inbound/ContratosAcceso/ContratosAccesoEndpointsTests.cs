using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Descarga del listado de contratos de acceso: los roles de los listados en los metadatos reales de la ruta, una línea por
/// contrato con los filtros de la pantalla, y un rastro que cuenta esas líneas sin guardar el texto buscado.
/// </summary>
public class ContratosAccesoEndpointsTests
{
    private static readonly Guid Norte = Guid.NewGuid(), Sur = Guid.NewGuid(), General = Guid.NewGuid();
    private static readonly Guid Andamios = Guid.NewGuid(), Montajes = Guid.NewGuid();

    // Un contrato general con dos Empresas contratistas y uno propio en otro Centro.
    private static readonly ContratoAccesoDto[] Contratos =
    [
        Contrato(Andamios, Norte) with { ContratoGeneralId = General, Nombre = "=Mantenimiento" },
        Contrato(Montajes, Norte) with { ContratoGeneralId = General, Nombre = "=Mantenimiento" },
        Contrato(Montajes, Sur, EstadoContratoAcceso.Suspendido) with { Tipo = TipoContratoAcceso.Recurrente },
    ];

    [Theory]
    [InlineData(Roles.ControlAcceso, false)]
    [InlineData(Roles.Cliente, false)]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, true)]
    [InlineData(Roles.Administrador, true)]
    public async Task La_descarga_exige_los_roles_de_los_listados(string rol, bool admitido)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IMediator>(Mediador(Contratos));
        builder.Services.AddSingleton<ResolutorContratosAcceso>();
        builder.Services.AddSingleton<IRegistroExportacionService>(new Registro());
        builder.Services.AddSingleton<IStringLocalizer<TextosContratosAcceso>>(new Claves());
        await using var app = builder.Build();
        app.MapContratosAccesoEndpoints();
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Should().ContainSingle().Subject;
        var autorizacion = new ServiceCollection().AddLogging().AddAuthorizationCore().BuildServiceProvider()
            .GetRequiredService<IAuthorizationService>();
        var usuario = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "Prueba"));

        endpoint.RoutePattern.RawText.Should().Be(ContratosAccesoEndpoints.RutaExcel);
        var politica = endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>().Should().ContainSingle().Subject;
        (await autorizacion.AuthorizeAsync(usuario, null, politica)).Succeeded.Should().Be(admitido);
        endpoint.Metadata.Should().NotContain(m => m is IAllowAnonymous);
    }

    [Fact]
    public async Task El_Excel_lleva_una_linea_por_contrato_y_el_rastro_las_cuenta()
    {
        var registro = new Registro();

        var filas = await ExportarAsync(registro);

        filas.Should().HaveCount(1 + 2, "la cabecera, el contrato general y el propio");
        filas[1][0].Should().EndWith("Mantenimiento");
        filas[1][1].Should().Be("ContratoGeneral");
        filas[1][3].Should().Be("Andamios Ebro, Montajes Sur", "el general es una sola línea con todas sus Empresas contratistas");
        filas[2][3].Should().Be("Montajes Sur");
        registro.Filas.Should().Be(2);
        registro.Entidad.Should().Be(nameof(ContratoAcceso));
    }

    [Fact]
    public async Task El_Excel_muestra_las_fechas_comunes_aunque_solo_quede_una_Participacion_acotada()
    {
        var general = Contratos[0];
        var acotada = general with
        {
            InicioGeneralSiAcotado = general.FechaInicio,
            FechaInicio = general.FechaInicio.AddDays(10),
            FechaFin = general.FechaInicio.AddDays(11),
        };
        var completa = await ExportarAsync(new Registro(), contratos: [general]);
        var parcial = await ExportarAsync(new Registro(), contratos: [acotada]);
        parcial[1][5].Should().Be(completa[1][5]).And.NotBeEmpty();
        parcial[1][6].Should().BeEmpty();
    }

    [Fact]
    public async Task Los_filtros_recortan_las_lineas_y_el_texto_buscado_no_llega_al_rastro()
    {
        var registro = new Registro();

        var filas = await ExportarAsync(registro, q: "andamios", centro: Norte.ToString());

        filas.Should().HaveCount(1 + 1);
        registro.Filas.Should().Be(1);
        registro.Criterios!["busqueda"].Should().Be("true");
        registro.Criterios["centro"].Should().Be(Norte.ToString());
        registro.Criterios.Values.Should().NotContain(v => v.Contains("andamios", StringComparison.OrdinalIgnoreCase));

        (await ExportarAsync(registro, estado: nameof(EstadoContratoAcceso.Suspendido))).Should().HaveCount(1 + 1);
        registro.Criterios.Should().NotContainKey("busqueda");
        (await ExportarAsync(registro, empresa: Guid.NewGuid().ToString())).Should().HaveCount(1);
        registro.Filas.Should().Be(0);
    }

    [Fact]
    public async Task Un_contrato_general_con_estados_distintos_lleva_el_de_cada_Empresa_contratista()
    {
        ContratoAccesoDto[] mixto = [Contratos[0], Contratos[1] with { Estado = EstadoContratoAcceso.Suspendido }];

        var filas = await ExportarAsync(new Registro(), estado: nameof(EstadoContratoAcceso.Suspendido), contratos: mixto);

        filas.Should().HaveCount(1 + 1, "se encuentra por el estado de cualquiera de ellas");
        filas[1][8].Should().Be("Andamios Ebro: EstadoActivo, Montajes Sur: EstadoSuspendido");
    }

    private static async Task<List<string[]>> ExportarAsync(
        Registro registro, string? q = null, string? empresa = null, string? centro = null, string? estado = null,
        ContratoAccesoDto[]? contratos = null)
    {
        var mediador = Mediador(contratos ?? Contratos);
        var resultado = await ContratosAccesoEndpoints.ExportarExcelAsync(
            mediador, new ResolutorContratosAcceso(mediador), registro, new Claves(), CancellationToken.None, q, empresa, centro, null, estado);
        using var libro = new XLWorkbook(resultado.Should().BeOfType<FileStreamHttpResult>().Subject.FileStream);
        return libro.Worksheet(1).RowsUsed().Select(f => f.Cells(1, 10).Select(c => c.GetString()).ToArray()).ToList();
    }

    private static MediadorPorFuncion Mediador(ContratoAccesoDto[] contratos) => new(peticion => peticion switch
    {
        ObtenerContratosAccesoQuery => contratos,
        ObtenerDatosDeFilasContratoAccesoQuery => contratos.Select(c =>
        {
            var empresa = c.EmpresaContratistaId == Andamios ? "Andamios Ebro" : "Montajes Sur";
            return new DatosFilaContratoAccesoDto(c.Id, empresa, null, c.CentroId == Norte ? "Planta Norte" : "Planta Sur", "Delta")
            {
                EmpresasParaBusqueda = [new EmpresaParaBusquedaDto(empresa, null)],
            };
        }).ToArray(),
        _ => throw new NotSupportedException(peticion.GetType().Name),
    });

    private static ContratoAccesoDto Contrato(Guid empresa, Guid centro, EstadoContratoAcceso estado = EstadoContratoAcceso.Activo) =>
        new(Guid.NewGuid(), Guid.NewGuid(), centro, empresa, new DateOnly(2026, 1, 1), null, null, EstaAbierto: true, VigenteHoy: true,
            null, Guid.NewGuid(), estado, null, null, null, null, null, null, []);

    private sealed class Registro : IRegistroExportacionService
    {
        public string? Entidad { get; private set; }
        public int? Filas { get; private set; }
        public IReadOnlyDictionary<string, string>? Criterios { get; private set; }

        public Task RegistrarAsync(string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios,
            CancellationToken cancellationToken = default)
        {
            (Entidad, Filas, Criterios) = (entidadTipo, filas, criterios);
            return Task.CompletedTask;
        }
    }

    private sealed class Claves : IStringLocalizer<TextosContratosAcceso>
    {
        public LocalizedString this[string name] => new(name, name);
        public LocalizedString this[string name, params object[] arguments] => new(name, name);
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
