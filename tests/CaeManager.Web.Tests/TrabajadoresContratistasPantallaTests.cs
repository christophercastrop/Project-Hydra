using System.Globalization;
using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.TrabajadoresContratistas;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Features.Inbound.TrabajadoresContratistas.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>El listado de Trabajadores de las Empresas contratistas que ve la Gestora CAE del Cliente empresarial. Datos ficticios.</summary>
public partial class TrabajadoresContratistasPantallaTests : BunitContext
{
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(5);
    private static readonly Guid EmpresaId = Guid.NewGuid();
    private static readonly Guid OtraEmpresaId = Guid.NewGuid();
    private static readonly ContratoAccesoDto Norte = Contrato(EmpresaId);
    private static readonly ContratoAccesoDto Sur = Contrato(EmpresaId);
    private static readonly ContratoAccesoDto Este = Contrato(OtraEmpresaId);

    private readonly MediadorDePrueba _mediador = new();
    private bool _escritura;

    public TrabajadoresContratistasPantallaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddScoped<ToastService>();
        Services.AddSingleton(new DisponibilidadEscrituraTrabajadoresContratistas("Development", () => _escritura ? "true" : null, () => null));
    }

    private sealed class MediadorDePrueba : IMediator
    {
        public IReadOnlyList<TrabajadorContratistaDto>? Trabajadores { get; set; } = [];
        public bool Falla { get; set; }
        public int LecturasDeContratos { get; private set; }
        public IReadOnlyList<ContratoAccesoDto> Contratos { get; set; } = [Norte, Sur, Este];
        public List<object> Escrituras { get; } = [];
        public Func<Result<ResultadoEscrituraTrabajadorContratista>> AlEscribir { get; set; } =
            () => Result.Exito(new ResultadoEscrituraTrabajadorContratista(Guid.NewGuid(), false, []));

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            switch (request)
            {
                case ObtenerTrabajadoresContratistasQuery:
                    return Falla ? throw new InvalidOperationException("Lectura no disponible") : (TResponse)(object)Trabajadores!;
                case ObtenerContratosAccesoQuery:
                    LecturasDeContratos++;
                    return (TResponse)(object)Contratos;
                case ObtenerDatosDeFilasContratoAccesoQuery q:
                    return (TResponse)(object)q.ContratoIds.Select(id => new DatosFilaContratoAccesoDto(
                        id, id == Este.Id ? "Andamios Ebro S.L." : "Montajes Moncayo S.L.", "B12345674",
                        id == Norte.Id ? "Planta Norte" : id == Sur.Id ? "Almacén Sur" : "Nave Este", null)).ToList();
                case DarDeAltaTrabajadorContratistaCommand or CorregirTrabajadorContratistaCommand:
                    Escrituras.Add(request);
                    return (TResponse)(object)AlEscribir();
                default:
                    throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");
            }
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private static ContratoAccesoDto Contrato(Guid empresaId) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), empresaId, new DateOnly(2020, 1, 1), new DateOnly(2099, 12, 31), null, true, true, null,
            Guid.NewGuid(), EstadoContratoAcceso.Activo, TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si, 1, 10, null, null,
            [new(Guid.NewGuid(), empresaId, EstadoParticipacionContrato.Activa, new DateOnly(2020, 1, 1), null)], Vinculado: true);

    private static TrabajadorContratistaDto Trabajador(
        string nombre, string apellidos, string? dni, params (ContratoAccesoDto Contrato, EstadoAsignacionTrabajadorContrato Estado)[] asignaciones) =>
        new(Guid.NewGuid(), asignaciones[0].Contrato.EmpresaContratistaId, nombre, apellidos, dni,
            asignaciones.Select(a => new AsignacionDeTrabajadorContratistaDto(Guid.NewGuid(), a.Contrato.Id, a.Contrato.CentroId, a.Estado)).ToList());

    private async Task<IRenderedComponent<TrabajadoresContratistas>> CargadaAsync()
    {
        var cut = Render<TrabajadoresContratistas>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("esqueleto-lista"), Plazo);
        return cut;
    }

    private void ConTresTrabajadores() => _mediador.Trabajadores =
    [
        Trabajador("Ana", "Abad", "12345678Z",
            (Norte, EstadoAsignacionTrabajadorContrato.Confirmada), (Sur, EstadoAsignacionTrabajadorContrato.Confirmada)),
        Trabajador("Bruno", "Bello", null, (Este, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)),
        Trabajador("Carla", "Cano", null, (Sur, EstadoAsignacionTrabajadorContrato.Rechazada)),
    ];

    private static string[] Nombres(IRenderedComponent<TrabajadoresContratistas> cut) =>
        cut.FindAll("tbody tr td:first-child").Select(c => c.TextContent.Trim()).ToArray();

    [Fact]
    public async Task Cada_fila_dice_DNI_completo_Empresa_contratista_Centros_y_estado_y_primero_va_lo_que_espera_decision()
    {
        ConTresTrabajadores();

        var cut = await CargadaAsync();

        Nombres(cut).Should().Equal("Bruno Bello", "Ana Abad", "Carla Cano");
        var filas = cut.FindAll("tbody tr").Select(f => f.TextContent).ToArray();
        filas[0].Should().Contain("Se ve al confirmar la asignación").And.Contain("Andamios Ebro S.L.").And.Contain("Nave Este").And.Contain("Por confirmar");
        filas[1].Should().Contain("12345678Z").And.Contain("Montajes Moncayo S.L.").And.Contain("Almacén Sur, Planta Norte").And.Contain("Confirmado");
        filas[2].Should().Contain("Sin asignar").And.Contain("Rechazado").And.NotContain("Almacén Sur");
    }

    [Fact]
    public async Task Filtra_por_nombre_DNI_Empresa_contratista_Centro_y_estado()
    {
        ConTresTrabajadores();
        var cut = await CargadaAsync();
        var buscador = cut.Find("input[data-filtro-pantalla]");

        await buscador.InputAsync(new ChangeEventArgs { Value = "12345678" });
        await cut.WaitForAssertionAsync(() => Nombres(cut).Should().Equal("Ana Abad"), Plazo);
        await cut.Find("button.limpiar-filtros-barra").ClickAsync(new MouseEventArgs());

        var pastillas = cut.FindComponents<PastillaFiltro>();
        await cut.InvokeAsync(() => pastillas[0].Instance.ValorChanged.InvokeAsync(OtraEmpresaId.ToString()));
        Nombres(cut).Should().Equal("Bruno Bello");
        await cut.InvokeAsync(() => pastillas[0].Instance.ValorChanged.InvokeAsync(string.Empty));

        await cut.InvokeAsync(() => pastillas[1].Instance.ValorChanged.InvokeAsync(Sur.CentroId.ToString()));
        Nombres(cut).Should().Equal("Ana Abad");
        await cut.InvokeAsync(() => pastillas[1].Instance.ValorChanged.InvokeAsync(string.Empty));

        var franja = cut.FindComponent<FranjaEstado>().Instance;
        await cut.InvokeAsync(() => franja.ValorChanged.InvokeAsync("Rechazado"));
        Nombres(cut).Should().Equal("Carla Cano");
        franja.Recuentos.Should().BeEquivalentTo(new Dictionary<string, int> { ["PorConfirmar"] = 1, ["Confirmado"] = 1, ["Rechazado"] = 1 });
    }

    // El estado resume todas las asignaciones de la persona: con un Centro filtrado, el rótulo evita leerlo como el de ese Centro.
    [Theory]
    [InlineData("es-ES", "Estado global", "Filtrar por estado global",
        "El estado es global: resume todas las asignaciones de cada Trabajador. Cambia los filtros o restablece la vista.")]
    [InlineData("ca-ES", "Estat global", "Filtrar per estat global",
        "L'estat és global: resumeix totes les assignacions de cada Treballador. Canvia els filtres o restableix la vista.")]
    public async Task Con_un_Centro_filtrado_el_estado_se_rotula_como_global(string idioma, string rotulo, string aria, string sinFilas)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            _mediador.Trabajadores =
            [
                Trabajador("Ana", "Abad", "12345678Z",
                    (Norte, EstadoAsignacionTrabajadorContrato.Confirmada), (Sur, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)),
                Trabajador("Carla", "Cano", null, (Sur, EstadoAsignacionTrabajadorContrato.Rechazada)),
            ];
            var cut = await CargadaAsync();

            await cut.InvokeAsync(() => cut.FindComponents<PastillaFiltro>()[1].Instance.ValorChanged.InvokeAsync(Norte.CentroId.ToString()));

            Nombres(cut).Should().Equal("Ana Abad");
            cut.Find("th.col-estado").TextContent.Trim().Should().Be(rotulo);
            var franja = cut.FindComponent<FranjaEstado>().Instance;
            franja.EtiquetaAccesible.Should().Be(aria);

            // En Norte consta confirmada, pero su estado global no: sin filas no hay cabecera y lo dice el aviso.
            await cut.InvokeAsync(() => franja.ValorChanged.InvokeAsync("Confirmado"));

            cut.FindComponent<EstadoVacio>().Instance.Descripcion.Should().Be(sinFilas);
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public async Task Sin_permiso_lo_dice_y_no_lo_presenta_como_una_lista_vacia()
    {
        _mediador.Trabajadores = null;

        var cut = await CargadaAsync();

        cut.Markup.Should().Contain("No puedes ver los Trabajadores").And.NotContain("Todavía no hay Trabajadores asignados");
        cut.FindAll("table").Should().BeEmpty();
        _mediador.LecturasDeContratos.Should().Be(0);
    }

    [Fact]
    public async Task Sin_Trabajadores_lo_dice()
    {
        var cut = await CargadaAsync();

        cut.Markup.Should().Contain("Todavía no hay Trabajadores asignados");
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_lectura_falla_ofrece_reintentar_y_recupera_la_lista()
    {
        ConTresTrabajadores();
        _mediador.Falla = true;
        var cut = await CargadaAsync();
        cut.Markup.Should().Contain("No se pudieron cargar los Trabajadores").And.NotContain("Lectura no disponible");

        _mediador.Falla = false;
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => Nombres(cut).Should().HaveCount(3), Plazo);
    }

    [Fact]
    public void La_ruta_no_admite_el_rol_Consulta_ni_a_quien_no_gestiona()
    {
        var roles = typeof(TrabajadoresContratistas).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .Cast<AuthorizeAttribute>().Single(a => a.Roles is not null).Roles!.Split(',');

        roles.Should().BeEquivalentTo("Administrador", "DireccionCae", "CoordinadorCae", "GestorCae");
    }
}
