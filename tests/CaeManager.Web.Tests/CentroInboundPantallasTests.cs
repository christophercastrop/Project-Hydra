using System.Globalization;
using System.Reflection;
using Bunit;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.CentrosPropios;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Web.Features.Inbound.CentroInbound;
using CaeManager.Web.Features.Inbound.CentroInbound.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Features.Inbound.InformacionDelCentro;
using CaeManager.Web.Features.Inbound.InformacionDelCentro.Pages;
using CaeManager.Web.Features.Inbound.Validacion;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las pantallas «Centro» (con Aptos hoy), «Centros» e «Información del Centro» de Inbound (tarjetas 14 y 15): rótulos, acciones,
/// estados y estados vacíos. Los datos ficticios (Logística Delta Sur S.A. y Montajes Moncayo S.L.) viven solo aquí: sin backend
/// (B-28) la pantalla real no pinta ninguno. La pantalla 15 con su publicación se prueba en InformacionDelCentroPaginaTests.
/// </summary>
public partial class CentroInboundPantallasTests : BunitContext
{
    private static readonly Guid CentroId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid ClienteId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid EmpresaId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid ContratoId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private sealed class MediadorDePrueba : IMediator
    {
        public bool CentroNoVisible { get; init; }

        /// <summary>Un segundo Centro visible, para navegar de un Centro a otro.</summary>
        public Guid? OtroCentro { get; set; }
        public IReadOnlyList<ContratoAccesoDto> Contratos { get; init; } = [];
        public IReadOnlyList<AptoHoyDto> AptosHoy { get; init; } = [];
        public Dictionary<Guid, int> Asignados { get; } = [];
        public Dictionary<Guid, string> Participantes { get; } = [];
        public List<ObtenerContratosAccesoQuery> PeticionesContratos { get; } = [];
        public List<ObtenerQueSeLePediraInboundQuery> PeticionesRequisitos { get; } = [];
        public Func<Guid, Task<ConciliacionAccesoDto?>> Conciliar { get; set; } = _ => throw new InvalidOperationException();
        public List<ObtenerListaEvacuacionDelCentroQuery> PeticionesEvacuacion { get; } = [];

        /// <summary>Lo que responde la lista de evacuación; por defecto, el servidor no la entrega.</summary>
        public Func<Task<ListaEvacuacionDto?>> Evacuacion { get; set; } = () => Task.FromResult<ListaEvacuacionDto?>(null);
        public Func<ObtenerQueSeLePediraInboundQuery, Result<QueSeLePediraInboundDto>> Requisitos { get; set; } =
            _ => Result.Fallo<QueSeLePediraInboundDto>(Error.Crear("Prueba", "Lectura no disponible"));

        /// <summary>
        /// Si está puesta, la respuesta a <see cref="ObtenerClientesAutorizadosQuery"/> espera a que el test la abra: así el test
        /// decide cuándo llega el render de FichaNoEncontrada que pasa de «volviendo» a «vacio».
        /// </summary>
        public TaskCompletionSource? PuertaAutorizados { get; set; }
        public TaskCompletionSource? PrimeraCargaContratos { get; set; }
        public CentrosPropiosDto Propios { get; set; } = CentrosPropiosDto.Ninguno;
        public List<CrearCentroPropioCommand> Altas { get; } = [];
        public Result<Guid> RespuestaAlta { get; set; } = Result.Exito(Guid.NewGuid());

        /// <summary>Nombre del Centro y del Cliente de cada contrato, cuando el test necesita varios Centros.</summary>
        public Dictionary<Guid, (string Centro, string Cliente)> Nombres { get; } = [];

        private IReadOnlyList<ContratoAccesoDto> Registrar(ObtenerContratosAccesoQuery q)
        {
            PeticionesContratos.Add(q);
            return Contratos.Where(c => q.CentroId is null || c.CentroId == q.CentroId).ToList();
        }

        private Result<Guid> Anotar(CrearCentroPropioCommand alta)
        {
            Altas.Add(alta);
            return RespuestaAlta;
        }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (request is ObtenerConciliacionAccesoQuery consulta)
                return (TResponse)(object)(await Conciliar(consulta.CentroId))!;
            if (request is ObtenerListaEvacuacionDelCentroQuery evacuacion)
            {
                PeticionesEvacuacion.Add(evacuacion);
                return (TResponse)(object)(await Evacuacion())!;
            }
            if (request is ObtenerQueSeLePediraInboundQuery requisitos)
            {
                PeticionesRequisitos.Add(requisitos);
                return (TResponse)(object)Requisitos(requisitos);
            }
            if (request is ObtenerClientesAutorizadosQuery && PuertaAutorizados is { } puerta)
                await puerta.Task;
            if (request is ObtenerContratosAccesoQuery && PrimeraCargaContratos is { } carga)
            {
                PrimeraCargaContratos = null;
                await carga.Task;
            }
            return (TResponse)(request switch
            {
                ObtenerCentroInboundPorIdQuery q => CentroNoVisible || (q.Id != CentroId && q.Id != OtroCentro) ? null! : (object)new CentroInboundDetalleDto(
                    q.Id, q.Id == CentroId ? "Planta Zaragoza Norte" : "Almacén Sur",
                    "Polígono Malpica, calle E, 12 · 50016 Zaragoza", "Logística Delta Sur S.A."),
                // Registra la petición: sin CentroId (listado) devuelve todos los contratos, así que que la ficha acota por su Centro
                // se comprueba sobre PeticionesContratos, no sobre los datos devueltos.
                ObtenerContratosAccesoQuery q => (object)Registrar(q),
                ObtenerCentrosPropiosQuery => Propios,
                CrearCentroPropioCommand alta => Anotar(alta),
                ObtenerAptosHoyDelCentroQuery q => q.CentroId == CentroId ? (object)AptosHoy : Array.Empty<AptoHoyDto>(),
                ObtenerDatosDeFilasContratoAccesoQuery q => q.ContratoIds.Select(id => new DatosFilaContratoAccesoDto(
                    id, "Montajes Moncayo S.L.", "B12345674",
                    Nombres.TryGetValue(id, out var nombres) ? nombres.Centro : "Planta Zaragoza Norte",
                    Nombres.ContainsKey(id) ? nombres.Cliente
                        : Propios.Centros.Any(c => c.Id == CentroId) ? null : "Logística Delta Sur S.A.")
                {
                    NombresPorParticipacion = q.IncluirNombresDeParticipaciones ? Participantes : null,
                }).ToList(),
                ObtenerActividadContratosAccesoQuery => Asignados,
                // FichaNoEncontrada lee el conjunto autorizado del usuario: sin ninguna empresa no hay selector de Tenant y pinta el
                // estado vacío con «Ir a la lista». Antes la respuesta era la excepción de «petición no prevista», que la ficha
                // también convierte en el estado vacío, de modo que estos tests pasaban por el camino de error.
                ObtenerClientesAutorizadosQuery => (IReadOnlyList<ClienteAutorizadoDto>)[],
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            });
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class AntiforgeryFalso : Microsoft.AspNetCore.Components.Forms.AntiforgeryStateProvider
    {
        public override Microsoft.AspNetCore.Components.Forms.AntiforgeryRequestToken? GetAntiforgeryToken() => null;
    }

    private sealed class AptosFalsos(IReadOnlyList<TrabajadorAptoHoy>? filas) : IAptosHoyDelCentro
    {
        // Datos solo para el Centro de prueba; con otro Id responde vacío.
        public Task<IReadOnlyList<TrabajadorAptoHoy>?> ObtenerAsync(
            Guid centroId, CancellationToken cancellationToken = default, IReadOnlyList<ContratoAccesoFila>? contratosResueltos = null) =>
            Task.FromResult(filas is null ? null : centroId == CentroId ? filas : (IReadOnlyList<TrabajadorAptoHoy>)[]);
    }

    private sealed class InformacionFalsa(IReadOnlyList<DocumentoInformacionCentro>? docs) : IInformacionDelCentro
    {
        public List<Guid?> Consultas { get; } = [];
        public int Devueltas { get; private set; }

        /// <summary>Si está puesta, la lectura de este Centro espera a que el test la abra (una carga lenta).</summary>
        public (Guid CentroId, TaskCompletionSource Puerta)? Lenta { get; set; }

        public async Task<IReadOnlyList<DocumentoInformacionCentro>?> ListarAsync(Guid? centroId, CancellationToken cancellationToken = default)
        {
            Consultas.Add(centroId);
            if (Lenta is { } lenta && lenta.CentroId == centroId)
                await lenta.Puerta.Task;
            Devueltas++;
            return docs is null || centroId is null ? docs : docs.Where(d => d.CentroId == centroId).ToList();
        }

        public Task<CentrosParaPublicar?> CentrosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CentrosParaPublicar?>(CentrosParaPublicar.SinPublicacion);

        public Task<ResultadoPublicacion> PublicarAsync(
            Guid centroId, string nombre, TipoInformacion tipo, ModalidadInformacion modalidad, ArchivoInformacion archivo,
            CancellationToken cancellationToken = default) => throw new NotSupportedException("la ficha del Centro no publica");

        public Task<ResultadoPublicacion> PublicarVersionAsync(
            Guid documentoId, Guid token, ArchivoInformacion archivo, string cambio, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("la ficha del Centro no publica");
    }

    public CentroInboundPantallasTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    private static ContratoAccesoDto Contrato(EstadoContratoAcceso estado = EstadoContratoAcceso.Activo) =>
        new(ContratoId, ClienteId, CentroId, EmpresaId, new DateOnly(2020, 1, 1), new DateOnly(2099, 12, 31), null, true, true, null,
            Guid.NewGuid(), estado, TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si, 1, 10, null, null,
            [new ParticipacionContratoAccesoDto(Guid.NewGuid(), EmpresaId, EstadoParticipacionContrato.Activa, new DateOnly(2020, 1, 1), null)]);

    private InformacionFalsa _informacion = new(null);
    private MediadorDePrueba _mediador = new();

    private void Preparar(
        IReadOnlyList<TrabajadorAptoHoy>? aptos = null, IReadOnlyList<DocumentoInformacionCentro>? docs = null,
        bool centroNoVisible = false, IReadOnlyList<AptoHoyDto>? aptosDelBackend = null, params ContratoAccesoDto[] contratos)
    {
        _mediador = new MediadorDePrueba { CentroNoVisible = centroNoVisible, Contratos = contratos, AptosHoy = aptosDelBackend ?? [] };
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.Configure<OpcionesValidacionInbound>(o => o.Habilitado = true);
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddSingleton<Microsoft.AspNetCore.Components.Forms.AntiforgeryStateProvider>(new AntiforgeryFalso());
        Services.AddScoped<CaeManager.Web.Components.DesignSystem.ToastService>();
        Services.AddScoped<CaeManager.Application.Common.ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        // Con filas del backend la pantalla usa el adaptador real, que es quien da formato a las fechas.
        if (aptosDelBackend is null)
            Services.AddScoped<IAptosHoyDelCentro>(_ => new AptosFalsos(aptos));
        else
            Services.AddScoped<IAptosHoyDelCentro, AptosHoyDelCentroConBackend>();
        _informacion = new InformacionFalsa(docs);
        Services.AddScoped<IInformacionDelCentro>(_ => _informacion);
    }

    private static TrabajadorAptoHoy Apto(string nombre, EstadoAptitudHoy estado, string? bloquea = null, string empresa = "Montajes Moncayo S.L.") =>
        new(Guid.NewGuid(), nombre, "***4512**", empresa, "Recurrente", estado, bloquea, bloquea is null ? "Siguiente vencimiento: 02/03/27" : "Vencido el 30/10/26");

    private static DocumentoInformacionCentro Documento(string nombre, bool alDia, string centro = "Planta Zaragoza Norte") =>
        new(Guid.NewGuid(), CentroId, centro, nombre, "Información de riesgos", ModalidadInformacion.Firmado, "v5", new DateOnly(2026, 11, 14),
            [new AcuseEmpresaContratista("Montajes Moncayo S.L.", alDia, alDia ? "Firmado" : "Acuse pendiente", "Jorge Royo Lacasta, gerente")],
            [new VersionInformacion("v5", new DateOnly(2026, 11, 14), "Nuevo sentido de circulación")]);

    // Las esperas de la clase son asíncronas y usan este plazo; las pantallas cargan con awaits reales (el doble cede el hilo
    // con Task.Yield). La #2331 las pasó a asíncronas suponiendo que la espera síncrona retenía el hilo del pool que necesitaba
    // la continuación; esa no era la causa del fallo de #2330 (ver FichaNoEncontradaAsync).
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(5);

    // Cargada solo cubre la carga de la pantalla: mira Markup, que bUnit reescribe en cada render que cambia el marcado, y
    // nunca el árbol del DOM.
    // Cuando la ficha no encuentra el Centro, FichaNoEncontrada hace todavía su propia lectura asíncrona: ese estado se espera
    // aparte, con FichaNoEncontradaAsync.
    private static async Task<IRenderedComponent<T>> CargadaAsync<T>(IRenderedComponent<T> cut) where T : IComponent
    {
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("esqueleto-lista"), Plazo);
        return cut;
    }

    // Causa de #2330. Tras CargadaAsync, la ficha no encontrada todavía tiene renders pendientes: el de FichaNoEncontrada al
    // terminar su lectura («volviendo» → «vacio») y el de EnlaceProfundoOtraEmpresa. bUnit 2.11.3 guarda el DOM analizado en
    // una caché sin sincronizar (RenderedComponent.Nodes: latestRenderNodes ??= Parse(Markup)); cada render que cambia el
    // marcado la vacía y luego escribe el Markup nuevo. Un FindAll desde el hilo del test lee el Markup viejo, lo analiza y guarda el resultado; si el
    // render de «vacio» cae entre esa lectura y esa escritura, la caché se queda con el DOM de «volviendo» y ningún render
    // posterior la vacía (el de EnlaceProfundoOtraEmpresa no cambia el marcado). Toda comprobación siguiente lee ese DOM viejo:
    // «Check count: 1», la colección vacía y el plazo agotado, por largo que sea. Por eso, mientras quede un render pendiente,
    // el DOM solo se lee dentro de la espera: bUnit corre cada comprobación en el despachador del renderizador, que es también
    // donde se pinta, así que lectura y render no se pueden intercalar. Cubierto por las dos pruebas de provocación de abajo.
    private static Task FichaNoEncontradaAsync(IRenderedComponent<FichaCentroInbound> cut) =>
        cut.WaitForAssertionAsync(() =>
        {
            cut.FindAll("[data-ficha-no-encontrada=vacio]").Should().ContainSingle();
            cut.FindAll("[role=tab]").Should().BeEmpty();
            cut.FindAll("table").Should().BeEmpty();
        }, Plazo);

    // ---------------------------------------------------------------- Centro (tarjeta 14)

    [Fact]
    public async Task El_Centro_sin_backend_enseña_la_cabecera_las_cuatro_pestañas_y_Aptos_hoy_no_disponible()
    {
        Preparar(contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        cut.Markup.Should().Contain("Planta Zaragoza Norte").And.Contain("Polígono Malpica");
        foreach (var pestana in new[] { "Aptos hoy", "Requisitos del Centro", "Empresas contratistas", "Información del Centro" })
            cut.FindAll("[role=tab]").Should().Contain(t => t.TextContent.Contains(pestana));
        cut.FindAll("[role=tab]").Should().HaveCount(4, "Concurrencia, Coordinación e Incidencias no entran en esta pantalla");
        cut.Markup.Should().Contain("nunca su motivo");
        cut.Markup.Should().Contain("Aptos hoy no está disponible");
        cut.FindAll("table").Should().BeEmpty("sin backend no se inventa ninguna fila");
        cut.Find("[data-kpi=aptos]").TextContent.Should().Contain("—");
    }

    [Fact]
    public async Task El_indicador_de_Empresas_contratistas_sale_de_los_contratos_reales()
    {
        Preparar(contratos: [Contrato(), Contrato(EstadoContratoAcceso.PendienteDeConfirmar), Contrato(EstadoContratoAcceso.Rechazado)]);

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        var kpi = cut.Find("[data-kpi=empresas]").TextContent;
        kpi.Should().Contain("1 con contrato activo").And.Contain("Pendientes de confirmar: 1 · Rechazados: 1");
    }

    [Theory]
    [InlineData("es-ES", "de 1 Trabajador", "1 apto", "1 contrato", "1 documento")]
    [InlineData("ca-ES", "/ 1 Treballador", "1 apte", "1 contracte", "1 document")]
    public async Task Los_indicadores_y_las_pestañas_del_Centro_concuerdan_en_singular(
        string idioma, string total, string apto, string contrato, string documento)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            Preparar(aptos: [Apto("Pilar Sanjuán Aznar", EstadoAptitudHoy.Apto)],
                docs: [Documento("Normas del Centro", alDia: false)], contratos: Contrato());
            var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

            cut.Find("[data-kpi=aptos] .cin-de").TextContent.Should().Be(total);
            cut.Find("[data-kpi=informacion] .inbound-kpi-valor").TextContent.Trim().Should().Be(documento);
            cut.FindAll("[role=tab] .pestanas-contador").Select(c => c.TextContent.Trim())
                .Should().Equal(apto, contrato, documento);
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_pestaña_Aptos_hoy_cuenta_los_aptos_como_la_tarjeta_y_no_los_marca_en_alerta(bool proyeccionCompleta)
    {
        // Tres aptos y un No apto: cantidades distintas, para que contar los No aptos no pueda pasar.
        EstadoAptitudInbound[] estados =
        [
            EstadoAptitudInbound.Apto, EstadoAptitudInbound.Apto, EstadoAptitudInbound.NoApto,
            proyeccionCompleta ? EstadoAptitudInbound.EnTolerancia : EstadoAptitudInbound.Apto,
        ];
        Preparar(aptosDelBackend: estados.Select((estado, i) => new AptoHoyDto(Guid.NewGuid(), $"Trabajador {i}", "****678Z",
            ContratoId, EmpresaId, null, estado, null, null, null, null, ProyeccionCompleta: proyeccionCompleta)).ToArray(),
            contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        cut.Find("[data-kpi=aptos] .inbound-kpi-valor").TextContent.Trim().Should().StartWith("3 ");
        var contador = cut.FindAll("[role=tab]")[0].QuerySelector(".pestanas-contador")!;
        contador.TextContent.Trim().Should().Be("3 aptos");
        contador.ClassList.Should().NotContain("pestanas-contador-alerta");
    }

    [Fact]
    public async Task Sin_datos_de_aptitud_la_pestaña_Aptos_hoy_va_sin_contador()
    {
        Preparar(aptos: null, contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        cut.FindAll("[role=tab]")[0].QuerySelector(".pestanas-contador").Should().BeNull();
    }

    [Fact]
    public async Task El_Trabajador_buscado_sale_primero_y_señalado_en_Aptos_hoy_y_uno_que_no_esta_no_deja_pista()
    {
        var buscado = Apto("Zoe Buscada", EstadoAptitudHoy.Apto);
        Preparar(aptos: [Apto("Ana Bloqueada", EstadoAptitudHoy.NoApto, "Seguro"), buscado], contratos: Contrato());
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navegacion.NavigateTo($"/inbound/centros/{CentroId}?trabajador={Guid.NewGuid()}");
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        cut.FindAll("tr[data-trabajador]").Select(f => f.TextContent.Contains("Ana Bloqueada")).Should().Equal(true, false);
        cut.FindAll("[aria-current=true]").Should().BeEmpty();
        await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Empresas contratistas")).ClickAsync(new MouseEventArgs());

        await cut.InvokeAsync(() => navegacion.NavigateTo($"/inbound/centros/{CentroId}?trabajador={buscado.TrabajadorId}"));

        await cut.WaitForAssertionAsync(() =>
        {
            var filas = cut.FindAll("tr[data-trabajador]");
            filas.Should().HaveCount(2, "vuelve a «Aptos hoy» aunque estuviera en otra pestaña");
            filas[0].GetAttribute("data-trabajador").Should().Be(buscado.TrabajadorId.ToString());
            filas[0].GetAttribute("aria-current").Should().Be("true");
            filas[1].HasAttribute("aria-current").Should().BeFalse();
        }, Plazo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Volver_a_elegir_al_mismo_Trabajador_lo_enseña_otra_vez_tras_cambiar_de_pestaña_o_de_filtro(bool pestaña)
    {
        var buscado = Apto("Zoe Buscada", EstadoAptitudHoy.Apto);
        Preparar(aptos: [Apto("Ana Apta", EstadoAptitudHoy.Apto), buscado], contratos: Contrato());
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var direccion = $"/inbound/centros/{CentroId}?trabajador={buscado.TrabajadorId}";
        navegacion.NavigateTo(direccion);
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        if (pestaña)
            await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Empresas contratistas")).ClickAsync(new MouseEventArgs());
        else
            await cut.Find("input[placeholder='Filtrar: Trabajador o DNI']").InputAsync(new ChangeEventArgs { Value = "Ana" });
        await cut.WaitForAssertionAsync(() => cut.FindAll("[aria-current=true]").Should().BeEmpty("control: ya no se ve"), Plazo);

        await cut.InvokeAsync(() => navegacion.NavigateTo(direccion));

        await cut.WaitForAssertionAsync(() =>
        {
            cut.FindAll("tr[data-trabajador]").Should().HaveCount(2);
            cut.Find("tr[aria-current=true]").GetAttribute("data-trabajador").Should().Be(buscado.TrabajadorId.ToString());
        }, Plazo);
    }

    [Fact]
    public async Task El_mismo_Trabajador_en_otro_Centro_vuelve_a_Aptos_hoy_aunque_estuviera_en_otra_pestaña()
    {
        var buscado = Apto("Zoe Buscada", EstadoAptitudHoy.Apto);
        Preparar(aptos: [buscado], contratos: Contrato());
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"/inbound/centros/{CentroId}?trabajador={buscado.TrabajadorId}");
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Empresas contratistas")).ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.FindAll("tr[data-trabajador]").Should().BeEmpty("control: otra pestaña"), Plazo);

        var otro = Guid.NewGuid();
        _mediador.OtroCentro = otro;
        cut.Render(p => p.Add(c => c.CentroId, otro));

        await cut.WaitForAssertionAsync(
            () => cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Aptos hoy"), Plazo);
    }

    [Fact]
    public async Task Un_identificador_de_Trabajador_mal_formado_en_la_direccion_no_rompe_la_ficha()
    {
        Preparar(aptos: [Apto("Ana Apta", EstadoAptitudHoy.Apto)], contratos: Contrato());
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"/inbound/centros/{CentroId}?trabajador=no-es-un-id");

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        cut.FindAll("tr[data-trabajador]").Should().ContainSingle().Which.HasAttribute("aria-current").Should().BeFalse();
    }

    [Fact]
    public async Task La_pestaña_Empresas_contratistas_lista_los_contratos_del_Centro_y_enlaza_a_su_detalle()
    {
        Preparar(contratos: Contrato());
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Empresas contratistas")).ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("Montajes Moncayo S.L.").And.Contain("B12345674");
        cut.Find("tbody button[aria-label='Copiar el CIF de Montajes Moncayo S.L.']").Should().NotBeNull("el CIF de la fila se copia");
        cut.Find($"a[href='/inbound/contratos/{ContratoId}']").Should().NotBeNull();
        cut.Markup.Should().Contain("Activo");
    }

    [Fact]
    public async Task La_pestaña_Empresas_contratistas_sin_contratos_dice_que_no_hay()
    {
        Preparar();
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Empresas contratistas")).ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("Este Centro no tiene contratos de acceso");
    }

    [Fact]
    public async Task Aptos_hoy_ordena_lo_que_bloquea_primero_filtra_y_no_muestra_motivo_medico()
    {
        Preparar(aptos:
        [
            Apto("Javier Lasheras Pueyo", EstadoAptitudHoy.Apto),
            Apto("Pilar Sanjuán Aznar", EstadoAptitudHoy.NoApto, "Certificado de aptitud"),
            Apto("Iván Bescós Lacasa", EstadoAptitudHoy.EnTolerancia, "Formación en prevención del puesto (art. 19 LPRL)"),
        ], contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        var filas = cut.FindAll("tbody tr").Select(f => f.TextContent).ToList();
        filas.Should().HaveCount(3);
        filas[0].Should().Contain("Pilar Sanjuán Aznar").And.Contain("No apto para el acceso").And.Contain("No puede entrar hoy").And.Contain("Certificado de aptitud");
        filas[1].Should().Contain("Iván Bescós Lacasa").And.Contain("Vencido · en tolerancia").And.Contain("Puede entrar hoy");
        cut.FindAll("tbody tr")[1].QuerySelector(".badge-tolerancia").Should().NotBeNull("«en tolerancia» lleva su tono propio, no el de «por vencer»");
        filas[2].Should().Contain("Javier Lasheras Pueyo").And.Contain("Apto para el acceso")
            .And.Contain("Sin requisitos que impidan la entrada", "pueden faltar requisitos no bloqueantes");
        cut.Markup.Should().Contain("***4512**");
        cut.Find("[data-kpi=aptos]").TextContent.Should().Contain("2").And.Contain("de 3 Trabajadores").And.Contain("En tolerancia: 1 · No aptos: 1");
        cut.Markup.Should().NotContain("médico", "Aptos hoy nunca muestra el motivo médico (plan de pantallas, § 5 bis)");
    }

    [Fact]
    public async Task Aptos_hoy_filtra_por_estado_y_dice_cuando_ningun_Trabajador_coincide()
    {
        Preparar(aptos: [Apto("Javier Lasheras Pueyo", EstadoAptitudHoy.Apto)], contratos: Contrato());
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        await cut.WaitForElementAsync("button.franja-estado-boton", Plazo);
        await cut.FindAll("button.franja-estado-boton").First(b => b.TextContent.Contains("No aptos")).ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Ningún Trabajador coincide con los filtros"), Plazo);
    }

    [Fact]
    public async Task Aptos_hoy_el_filtro_por_Empresa_contratista_encuentra_al_Trabajador_por_cualquiera_de_sus_Empresas()
    {
        var deUna = Apto("Pilar Sanjuán Aznar", EstadoAptitudHoy.NoApto, "Seguro de responsabilidad civil", empresa: "Instalaciones Cinca S.L.");
        var enDos = deUna with { EmpresasContratistas = ["Instalaciones Cinca S.L.", "Montajes Moncayo S.L."] };
        Preparar(aptos: [enDos, Apto("Javier Lasheras Pueyo", EstadoAptitudHoy.Apto, empresa: "Instalaciones Cinca S.L.")], contratos: Contrato());
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        await cut.FindAll("button").First(b => b.TextContent.Contains("Empresa contratista")).ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitemradio]").First(i => i.TextContent.Contains("Montajes Moncayo S.L.")).ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.FindAll("tbody tr").Select(f => f.TextContent).Should()
            .ContainSingle("solo está en Montajes Moncayo el Trabajador con dos Empresas").Which.Should().Contain("Pilar Sanjuán Aznar"),
            Plazo);
    }

    public static TheoryData<string, string, string, string> VaciosDeAptosHoy()
    {
        var datos = new TheoryData<string, string, string, string>();
        foreach (var caso in new[] { "activo", "finalizado", "futuro", "suspendido", "pendiente", "ninguno" })
        {
            datos.Add(caso, "es-ES", "No hay Trabajadores que mostrar como aptos hoy",
                "Para aparecer aquí, un Trabajador necesita una asignación confirmada y vigente en este Centro, en un contrato de acceso activo y vigente hoy en el que participe su Empresa contratista, y al menos un documento suyo validado en ese contrato.");
            datos.Add(caso, "ca-ES", "No hi ha Treballadors per mostrar com a aptes avui",
                "Per aparèixer aquí, un Treballador necessita una assignació confirmada i vigent en aquest Centre, en un contracte d'accés actiu i vigent avui en què participi la seva Empresa contractista, i almenys un document seu validat en aquest contracte.");
        }

        return datos;
    }

    [Theory]
    [MemberData(nameof(VaciosDeAptosHoy))]
    public async Task Aptos_hoy_vacio_dice_lo_que_hace_falta_sin_afirmar_la_causa(string caso, string idioma, string titulo, string ayuda)
    {
        // Mutante: volver a negar las asignaciones. La lista vacía no lo demuestra: puede haberlas sin confirmar, sin documento
        // validado o en un contrato suspendido.
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(idioma);
            await VacioSinCausaAsync(caso, titulo, ayuda);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    private async Task VacioSinCausaAsync(string caso, string titulo, string ayuda)
    {
        Preparar(aptos: [], contratos: caso switch
        {
            "activo" => [Contrato()],
            "finalizado" => [Contrato() with { FechaFin = new DateOnly(2021, 1, 1), VigenteHoy = false }],
            "futuro" => [Contrato() with { FechaInicio = new DateOnly(2090, 1, 1), FechaFin = new DateOnly(2091, 1, 1), VigenteHoy = false }],
            "suspendido" => [Contrato(EstadoContratoAcceso.Suspendido)],
            "pendiente" => [Contrato(EstadoContratoAcceso.PendienteDeConfirmar)],
            _ => [],
        });

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        // Texto exacto: una frase más sobre las asignaciones también fallaría.
        var boton = TextoDelBoton(titulo);
        var vacio = cut.Find("[data-pieza=aptos-hoy] .estado-vacio").TextContent;
        SinEspacios(vacio).Should().Be(SinEspacios(titulo + ayuda + boton));

        static string SinEspacios(string texto) => string.Concat(texto.Where(c => !char.IsWhiteSpace(c)));
        static string TextoDelBoton(string titulo) =>
            titulo.StartsWith("No hi ha", StringComparison.Ordinal) ? "Veure Empreses contractistes" : "Ver Empresas contratistas";
    }

    [Fact]
    public async Task Aptos_hoy_vacio_lleva_a_las_Empresas_contratistas()
    {
        Preparar(aptos: [], contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        await cut.FindAll("button").First(b => b.TextContent.Contains("Ver Empresas contratistas")).ClickAsync(new MouseEventArgs());

        cut.Find($"a[href='/inbound/contratos/{ContratoId}']").Should().NotBeNull();
    }

    [Theory]
    [InlineData("es-ES", "Apto para el acceso", "No apto para el acceso")]
    [InlineData("ca-ES", "Apte per a l’accés", "No apte per a l’accés")]
    public async Task Aptos_hoy_dice_que_la_aptitud_es_para_el_acceso_y_no_medica(string idioma, string apto, string noApto)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            AptoHoyDto Fila(string nombre, EstadoAptitudInbound estado) => new(Guid.NewGuid(), nombre, "12345678Z", ContratoId, EmpresaId,
                TipoContratoAcceso.Recurrente, estado, null, null, null, null);
            Preparar(aptosDelBackend: [Fila("Ana Pérez", EstadoAptitudInbound.NoApto), Fila("Luis Gil", EstadoAptitudInbound.Apto)], contratos: Contrato());

            var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

            var filas = cut.FindAll("[data-pieza=aptos-hoy] tbody tr").Select(f => f.TextContent).ToList();
            filas.Single(f => f.Contains("Ana Pérez")).Should().Contain(noApto);
            filas.Single(f => f.Contains("Luis Gil")).Should().Contain(apto);
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public async Task Aptos_hoy_explica_la_reemision_sin_decir_que_todo_esta_validado()
    {
        Preparar(aptosDelBackend:
        [
            new AptoHoyDto(Guid.NewGuid(), "Ana Pérez", "12345678Z", ContratoId, EmpresaId, TipoContratoAcceso.Recurrente,
                EstadoAptitudInbound.NoApto, null, null, CausaNoAptitudInbound.RequiereReemision, null),
        ], contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        cut.Find("[data-pieza=aptos-hoy] tbody tr").TextContent.Should().Contain("No apto para el acceso")
            .And.Contain("La credencial de acceso ya no permite entrar. Revócala o regenérala.")
            .And.NotContain("Sin requisitos que impidan la entrada").And.NotContain("Todo validado").And.NotContain("12345678Z");
    }

    [Fact]
    public async Task Aptos_hoy_con_datos_enseña_sus_cuatro_columnas_la_nota_los_filtros_y_el_detalle_de_fechas()
    {
        // Las fechas llegan como DateOnly y las formatea el adaptador real, no el fixture.
        Preparar(aptosDelBackend:
        [
            new AptoHoyDto(Guid.NewGuid(), "Pilar Sanjuán Aznar", "12345678Z", ContratoId, EmpresaId, TipoContratoAcceso.Recurrente,
                EstadoAptitudInbound.NoApto, "Carné de operador de plataforma elevadora", SujetoDelRequisitoInbound.Trabajador,
                CausaNoAptitudInbound.Vencido, new DateOnly(2026, 10, 30)),
            new AptoHoyDto(Guid.NewGuid(), "Javier Lasheras Pueyo", "87654321X", ContratoId, EmpresaId, TipoContratoAcceso.Recurrente,
                EstadoAptitudInbound.Apto, null, null, null, new DateOnly(2027, 3, 2)),
        ], contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        _mediador.PeticionesContratos.Should().ContainSingle("Aptos hoy reutiliza los nombres de la misma carga de la ficha");
        var panel = cut.Find("[data-pieza=aptos-hoy]");
        panel.QuerySelectorAll("thead th").Select(th => th.TextContent.Trim())
            .Should().Equal("Trabajador", "Empresa contratista", "Hoy", "Lo que bloquea o vence");
        panel.QuerySelector("[role=note]")!.TextContent.Should().Contain("Consulta informativa del día; no registra entradas");
        panel.QuerySelector("input[placeholder='Filtrar: Trabajador o DNI']").Should().NotBeNull();
        panel.TextContent.Should().Contain("Todos").And.Contain("En tolerancia").And.Contain("No aptos");
        var filas = cut.FindAll("[data-pieza=aptos-hoy] tbody tr").Select(f => f.TextContent).ToList();
        filas[0].Should().Contain("Montajes Moncayo S.L.").And.Contain("****678Z").And.Contain("Vencido el 30/10/2026");
        filas[1].Should().Contain("Montajes Moncayo S.L.").And.Contain("****321X").And.Contain("Siguiente vencimiento: 02/03/2027");
    }

    [Fact]
    public async Task Aptos_hoy_con_la_proyeccion_restringida_no_pinta_requisito_ni_Todo_validado_ni_tipo_de_contrato()
    {
        // Sin ValidarInbound la Query devuelve las filas ya restringidas (duda 6): nombre, DNI parcial, Empresa y apto o no apto.
        Preparar(aptosDelBackend:
        [
            new AptoHoyDto(Guid.NewGuid(), "Pilar Sanjuán Aznar", "****678Z", ContratoId, EmpresaId, null,
                EstadoAptitudInbound.NoApto, null, null, null, null, ProyeccionCompleta: false),
            new AptoHoyDto(Guid.NewGuid(), "Javier Lasheras Pueyo", "****321X", ContratoId, EmpresaId, null,
                EstadoAptitudInbound.Apto, null, null, null, null, ProyeccionCompleta: false),
        ], contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        var panel = cut.Find("[data-pieza=aptos-hoy]");
        panel.QuerySelectorAll("thead th").Select(th => th.TextContent.Trim()).Should().Equal("Trabajador", "Empresa contratista", "Hoy");
        panel.QuerySelector("[role=note]")!.TextContent.Should().Contain("Consulta informativa del día").And.NotContain("requisito");
        panel.TextContent.Should().NotContain("En tolerancia", "la restringida no tiene ese estado: la franja no lo ofrece");
        cut.Find("[data-kpi=aptos] .inbound-secundario").TextContent.Should().Be("1 no apto");
        cut.Markup.Should().NotContainEquivalentOf("en tolerancia", "el indicador tampoco lo cuenta");
        var filas = cut.FindAll("[data-pieza=aptos-hoy] tbody tr").Select(f => f.TextContent).ToList();
        filas.Should().HaveCount(2);
        filas.Should().OnlyContain(f => f.Contains("Montajes Moncayo S.L.") && !f.Contains("Sin requisitos que impidan la entrada") && !f.Contains("—"));
        filas.Should().ContainSingle(f => f.Contains("No puede entrar hoy"));
    }

    [Fact]
    public async Task Aptos_hoy_ordena_por_estado_despues_por_la_Empresa_de_la_fila_y_al_final_por_nombre()
    {
        // La Empresa de la fila de la proyección restringida es la del contrato más reciente (P3, revisión, punto 5): la pantalla ordena
        // por esa Empresa, no por la del que da el estado.
        Preparar(aptos:
        [
            Apto("Javier Lasheras Pueyo", EstadoAptitudHoy.Apto, empresa: "Montajes Moncayo S.L."),
            Apto("Pilar Sanjuán Aznar", EstadoAptitudHoy.Apto, empresa: "Instalaciones Cinca S.L."),
            Apto("Iván Bescós Lacasa", EstadoAptitudHoy.NoApto, "Seguro de responsabilidad civil", empresa: "Montajes Moncayo S.L."),
            Apto("Sonia Ferrer Lahoz", EstadoAptitudHoy.Apto, empresa: "Instalaciones Cinca S.L."),
        ], contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        var filas = cut.FindAll("[data-pieza=aptos-hoy] tbody tr").Select(f => f.TextContent).ToList();
        filas.Should().HaveCount(4);
        filas[0].Should().Contain("Iván Bescós Lacasa", "primero lo que no deja entrar");
        filas[1].Should().Contain("Pilar Sanjuán Aznar", "dentro de los aptos, la Empresa Instalaciones Cinca va antes que Montajes Moncayo");
        filas[2].Should().Contain("Sonia Ferrer Lahoz");
        filas[3].Should().Contain("Javier Lasheras Pueyo");
    }

    [Fact]
    public void El_modelo_de_Aptos_hoy_no_tiene_ninguna_propiedad_de_motivo_medico()
    {
        var propiedades = typeof(TrabajadorAptoHoy).GetProperties().Select(p => p.Name).ToList();

        propiedades.Should().NotContain(n => n.Contains("Motivo", StringComparison.OrdinalIgnoreCase) || n.Contains("Medic", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Salud", StringComparison.OrdinalIgnoreCase) || n.Contains("Clinic", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Un_CentroId_vacio_no_deja_la_ficha_cargando()
    {
        Preparar(contratos: Contrato()); // el Centro de prueba es visible; Guid.Empty no es ninguno

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, Guid.Empty)));

        await FichaNoEncontradaAsync(cut);
        cut.Markup.Should().NotContain("esqueleto-lista");
    }

    [Fact]
    public async Task Un_contrato_repetido_de_la_misma_Empresa_cuenta_una_vez_en_el_indicador()
    {
        Preparar(contratos: [Contrato(), Contrato()]);

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        cut.Find("[data-kpi=empresas]").TextContent.Should().Contain("1 con contrato activo");
        _mediador.PeticionesContratos.Should().ContainSingle().Which.CentroId.Should().Be(CentroId, "la ficha pide solo los contratos de su Centro");
        _informacion.Consultas.Should().Equal([(Guid?)CentroId], "la ficha pide la información de su Centro, no la de todos");
    }

    [Fact]
    public async Task Requisitos_del_Centro_separan_los_sujetos_y_cuentan_los_tipos_ya_fusionados()
    {
        Preparar();
        var tipo = Guid.NewGuid();
        RequisitoQueSePideDto Pedido(string nombre) =>
            new(tipo, nombre, NivelExigencia.N3, EfectoRequisito.BloqueaAcceso, null, []);
        _mediador.Requisitos = q => Result.Exito(new QueSeLePediraInboundDto(
            q.CentroId!.Value, ClienteId, null, null, [Pedido("Seguro")], [Pedido("Formación")]));

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        _mediador.PeticionesRequisitos.Should().Equal(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(CentroId));
        cut.Find("[data-kpi=requisitos] .inbound-kpi-valor").TextContent.Should().Be("2");
        await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Requisitos del Centro")).ClickAsync(new MouseEventArgs());
        var grupos = cut.FindAll("[data-pieza=requisitos-centro] section");
        grupos[0].TextContent.Should().Contain("Empresa contratista").And.Contain("Seguro").And.NotContain("Formación");
        grupos[1].TextContent.Should().Contain("Trabajadores").And.Contain("Formación").And.NotContain("Seguro");
        // El sujeto de un requisito no es un recuento de personas confirmadas.
        cut.Find("[data-kpi=requisitos]").TextContent.Should().Contain("Trabajadores 1");
        grupos[1].TextContent.Should().NotContain("confirmados");
    }

    [Fact]
    public async Task Requisitos_sin_exigencias_dan_cero()
    {
        Preparar();
        _mediador.Requisitos = _ => Result.Exito(new QueSeLePediraInboundDto(CentroId, ClienteId, null, null, [], []));
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        cut.Find("[data-kpi=requisitos] .inbound-kpi-valor").TextContent.Should().Be("0");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requisitos_del_Centro_sin_lectura_dejan_el_indicador_sin_dato(bool excepcion)
    {
        Preparar(contratos: Contrato());
        if (excepcion)
            _mediador.Requisitos = _ => throw new TimeoutException();
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        cut.Find("[data-kpi=requisitos] .inbound-kpi-valor").TextContent.Should().Be("—");
        cut.Find("[data-kpi=empresas]").TextContent.Should().Contain("1 con contrato activo");
        await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Requisitos del Centro")).ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("Los requisitos del Centro no están disponibles");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Aptos_por_Empresa_contratista_distingue_homonimas_y_no_duplica_entre_contratos(bool repetida)
    {
        ContratoAccesoDto Vinculado(Guid empresa) => Contrato() with
        {
            Id = Guid.NewGuid(),
            EmpresaContratistaId = empresa,
            Vinculado = true,
            Participaciones = [new(Guid.NewGuid(), empresa, EstadoParticipacionContrato.Activa, new DateOnly(2020, 1, 1), null)],
        };
        var primero = Vinculado(EmpresaId);
        var segundo = Vinculado(Guid.NewGuid());
        var tercero = Vinculado(repetida ? EmpresaId : Guid.NewGuid());
        var retirado = Vinculado(EmpresaId);
        retirado = retirado with
        {
            Participaciones = [retirado.Participaciones.Single() with
            {
                Estado = EstadoParticipacionContrato.Retirada, FechaRetirada = new DateOnly(2021, 1, 1),
            }],
        };
        AptoHoyDto Fila(ContratoAccesoDto contrato, EstadoAptitudInbound estado, params Guid[] empresas) =>
            new(Guid.NewGuid(), "Ana", "12345678Z", contrato.Id, contrato.EmpresaContratistaId, null, estado,
                null, null, null, null, EmpresasContratistaIds: empresas);
        Preparar(aptosDelBackend:
        [
            Fila(primero, EstadoAptitudInbound.Apto, EmpresaId, segundo.EmpresaContratistaId),
            Fila(primero, EstadoAptitudInbound.EnTolerancia),
            Fila(tercero, EstadoAptitudInbound.NoApto),
        ], contratos: [primero, segundo, tercero, retirado]);
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Empresas contratistas")).ClickAsync(new MouseEventArgs());
        string Cuenta(Guid id) => cut.Find($"[data-contrato='{id}'] td:nth-child(4) span").TextContent;
        // La cifra cuenta a quien puede entrar en el Centro aunque sea por otro contrato, y la columna lo dice.
        cut.FindAll("th").Select(t => t.TextContent.Trim()).Should().Contain("Aptos hoy, por cualquier contrato");
        Cuenta(primero.Id).Should().Be(repetida ? "—" : "2");
        Cuenta(segundo.Id).Should().Be("1");
        Cuenta(tercero.Id).Should().Be(repetida ? "—" : "0");
        Cuenta(retirado.Id).Should().Be("—");
    }

    [Fact]
    public async Task Aptos_por_Empresa_contratista_solo_se_atribuyen_a_contratos_vigentes_vinculados_y_de_su_Empresa_principal()
    {
        var alta = new DateOnly(2020, 1, 1);
        ContratoAccesoDto Con(Guid empresa, bool vigente = true, bool vinculado = true, params Guid[] tambien) => Contrato() with
        {
            Id = Guid.NewGuid(),
            EmpresaContratistaId = empresa,
            Vinculado = vinculado,
            VigenteHoy = vigente,
            Participaciones =
            [
                new(Guid.NewGuid(), empresa, EstadoParticipacionContrato.Activa, alta, null),
                .. tambien.Select(e => new ParticipacionContratoAccesoDto(Guid.NewGuid(), e, EstadoParticipacionContrato.Activa, alta, null)),
            ],
        };
        AptoHoyDto Fila(ContratoAccesoDto contrato, params Guid[] empresas) =>
            new(Guid.NewGuid(), "Ana", "12345678Z", contrato.Id, contrato.EmpresaContratistaId, null, EstadoAptitudInbound.Apto,
                null, null, null, null, EmpresasContratistaIds: empresas);
        // La misma Empresa con un contrato vigente y otro que ya no lo es: el segundo no puede volver ambiguo al primero.
        var empresaConHistorial = Guid.NewGuid();
        var vigente = Con(empresaConHistorial);
        var noVigente = Con(empresaConHistorial, vigente: false);
        // Un contrato sin vincular a un Tenant contratista no recibe el recuento de su Empresa.
        var sinVincular = Con(Guid.NewGuid(), vinculado: false);
        // Una Empresa que solo participa en un contrato ajeno no le pone su recuento: el contrato lleva el de su principal.
        var principal = Guid.NewGuid();
        var participante = Guid.NewGuid();
        var compartido = Con(principal, tambien: [participante]);
        Preparar(aptosDelBackend:
        [
            Fila(vigente),
            Fila(sinVincular),
            Fila(compartido, participante),
            Fila(compartido),
        ], contratos: [vigente, noVigente, sinVincular, compartido]);
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Empresas contratistas")).ClickAsync(new MouseEventArgs());
        string Cuenta(Guid id) => cut.Find($"[data-contrato='{id}'] td:nth-child(4) span").TextContent;

        Cuenta(vigente.Id).Should().Be("1");
        Cuenta(noVigente.Id).Should().Be("—");
        Cuenta(sinVincular.Id).Should().Be("—");
        Cuenta(compartido.Id).Should().Be("2");
    }

    [Theory]
    [InlineData(null, "—")]
    [InlineData(0, "Sin asignar")]
    [InlineData(4, "4")]
    public async Task Sin_dato_de_asignaciones_el_contrato_no_dice_Sin_asignar(int? asignados, string esperado)
    {
        Preparar(contratos: Contrato());
        if (asignados is { } cuantos)
            _mediador.Asignados[ContratoId] = cuantos;
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Empresas contratistas")).ClickAsync(new MouseEventArgs());

        cut.Find($"[data-contrato='{ContratoId}'] td:nth-child(5)").TextContent.Trim().Should().Be(esperado);
    }

    [Fact]
    public async Task El_listado_de_Centros_nombra_tambien_a_las_Empresas_participantes()
    {
        var principal = Guid.NewGuid();
        var participante = Guid.NewGuid();
        Preparar(contratos: Contrato() with
        {
            Participaciones =
            [
                new(principal, EmpresaId, EstadoParticipacionContrato.Activa, new DateOnly(2020, 1, 1), null),
                new(participante, Guid.NewGuid(), EstadoParticipacionContrato.Activa, new DateOnly(2020, 1, 1), null),
            ],
        });
        _mediador.Participantes[principal] = "Montajes Moncayo S.L.";
        _mediador.Participantes[participante] = "Pinturas Ebro S.L.";

        var cut = await CargadaAsync(Render<CentrosInbound>());

        cut.Markup.Should().Contain("Montajes Moncayo S.L.").And.Contain("Pinturas Ebro S.L.");
        cut.Find("tbody tr").TextContent.Should().Contain("2 con contrato activo");

        await cut.FindAll(".pfb-disparador").Last().ClickAsync(new MouseEventArgs());
        cut.Find(".pfb-buscar").GetAttribute("aria-label").Should().Be("Buscar en Empresa contratista");
        await cut.Find(".pfb-buscar").InputAsync(new ChangeEventArgs { Value = "ebro" });
        cut.FindAll(".pfb-opcion").Should().ContainSingle().Which.TextContent.Should().Be("Pinturas Ebro S.L.");
        await cut.Find(".pfb-opcion").ClickAsync(new MouseEventArgs());
        cut.Find(".pfb-valor").TextContent.Should().Be("Pinturas Ebro S.L.");
        cut.FindAll("tr[data-centro]").Should().ContainSingle();

        var ficha = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        ficha.Find("[data-kpi=empresas]").TextContent.Should().Contain("2 con contrato activo");
        await ficha.FindAll("[role=tab]").First(t => t.TextContent.Contains("Empresas contratistas")).ClickAsync(new MouseEventArgs());
        ficha.Find($"[data-contrato='{ContratoId}'] td:nth-child(1)").TextContent.Should()
            .Contain("Montajes Moncayo S.L.").And.Contain("Pinturas Ebro S.L.");
    }

    [Fact]
    public async Task La_pestaña_Informacion_del_Centro_muestra_los_acuses_y_enlaza_a_la_pantalla_15()
    {
        Preparar(docs: [Documento("Normas de seguridad del Centro", alDia: false)], contratos: Contrato());
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        await cut.FindAll("[role=tab]").First(t => t.TextContent.Contains("Información del Centro")).ClickAsync(new MouseEventArgs());

        var kpi = cut.Find("[data-kpi=informacion]").TextContent;
        kpi.Should().Contain("1 documento").And.Contain("1 con acuses pendientes");
        cut.Markup.Should().Contain("Normas de seguridad del Centro").And.Contain("Empresas que firmaron: 0/1").And.Contain("Pendientes: 1");
        cut.Markup.Should().NotContain("asignar a nadie", "recorte del 2026-12-10: no hay bloqueo CA-8");
        cut.Find("a[href='/inbound/informacion-centro']").Should().NotBeNull();
    }

    [Fact]
    public async Task Si_cambia_el_Centro_con_una_carga_en_curso_la_carga_vieja_no_pinta_nada()
    {
        var otro = Guid.NewGuid();
        var puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Preparar(docs: [Documento("Normas de seguridad del Centro", alDia: false)], contratos: Contrato());
        _mediador.OtroCentro = otro;
        _informacion.Lenta = (CentroId, puerta);
        var cut = Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId));
        // La carga bloqueada no renderiza, así que WaitForAssertion no volvería a mirar: se espera la consulta en el doble.
        for (var i = 0; i < 100 && _informacion.Consultas.Count == 0; i++)
            await Task.Delay(50);
        _informacion.Consultas.Should().Equal([(Guid?)CentroId]);

        // Mientras la ficha de «Planta Zaragoza Norte» espera su Información del Centro, se navega a «Almacén Sur».
        cut.Render(p => p.Add(c => c.CentroId, otro));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-kpi=informacion]").TextContent.Should().Contain("0 documentos"), Plazo);
        cut.Find("h1").TextContent.Should().Contain("Almacén Sur");

        var devueltas = _informacion.Devueltas;
        puerta.SetResult();
        // La carga vieja termina sin renderizar: se espera a que el doble la devuelva y a que el dispatcher procese su continuación.
        for (var i = 0; i < 200 && _informacion.Devueltas == devueltas; i++)
            await Task.Delay(25);
        _informacion.Devueltas.Should().Be(devueltas + 1, "la carga vieja tiene que haber terminado antes de comprobar que no pinta");
        await cut.InvokeAsync(() => { });

        cut.Find("h1").TextContent.Should().Contain("Almacén Sur");
        cut.Find("[data-kpi=informacion]").TextContent.Should().Contain("0 documentos")
            .And.NotContain("con acuses pendientes", "la Información del Centro del primer Centro no se pinta en la ficha del segundo");
        _mediador.PeticionesRequisitos.Should().Equal(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(otro));
    }
    [Fact]
    public async Task Un_Centro_que_no_es_visible_dice_que_no_se_encuentra()
    {
        Preparar(centroNoVisible: true);

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        // La ficha cae en FichaNoEncontrada (no en el error de carga con «Reintentar»).
        await FichaNoEncontradaAsync(cut);
        _mediador.PeticionesContratos.Should().BeEmpty();
        cut.Markup.Should().NotContain("Reintentar").And.NotContain("esqueleto-lista");
    }

    // ---------------------------------------------------------------- Provocación de #2330

    /// <summary>
    /// Retiene, en un hilo propio, el cerrojo interno del analizador HTML de bUnit (<c>BunitHtmlParser.parserLock</c>, singleton
    /// del contexto). <c>RenderedComponent.Nodes</c> lee el Markup ANTES de entrar en ese cerrojo, así que un FindAll que llegue
    /// mientras está tomado se queda parado con el Markup que leyó: el test decide qué pasa entre esa lectura y la escritura de
    /// la caché. Depende de un detalle interno de bUnit 2.11.3; si cambia, falla aquí con el motivo, no en silencio.
    /// </summary>
    private sealed class CerrojoDelAnalizador : IDisposable
    {
        private readonly ManualResetEventSlim _soltar = new();
        private readonly Thread _hilo;

        public CerrojoDelAnalizador(IServiceProvider servicios)
        {
            var tipo = typeof(BunitContext).Assembly.GetType("Bunit.Rendering.BunitHtmlParser")
                ?? throw new InvalidOperationException("bUnit ya no tiene Bunit.Rendering.BunitHtmlParser: revisa la provocación de #2330.");
            var cerrojo = tipo.GetField("parserLock", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(servicios.GetRequiredService(tipo))
                ?? throw new InvalidOperationException("BunitHtmlParser ya no tiene parserLock: revisa la provocación de #2330.");
            // Sin using: si la espera de abajo vence, el hilo auxiliar aún puede llamar a Set.
            var tomado = new ManualResetEventSlim();
            _hilo = new Thread(() =>
            {
                lock (cerrojo)
                {
                    tomado.Set();
                    _soltar.Wait();
                }
            })
            {
                IsBackground = true,
            };
            _hilo.Start();
            if (!tomado.Wait(Plazo))
            {
                // Sin Dispose: si el hilo llegara a tomar el cerrojo más tarde no lo soltaría nunca, y el Dispose del
                // analizador (que también lo toma) colgaría la ejecución en vez de dar un rojo.
                _soltar.Set();
                throw new InvalidOperationException("El hilo auxiliar no tomó el cerrojo del analizador de bUnit a tiempo.");
            }
        }

        public void Dispose()
        {
            _soltar.Set();
            _hilo.Join();
            _soltar.Dispose();
        }
    }

    /// <summary>
    /// Fuerza el entrelazado del fallo de #2330 sin depender de la carga de la máquina: con la ficha en «volviendo», lanza
    /// <paramref name="comprobar"/> en un hilo propio, espera a que ese hilo quede parado en el cerrojo del analizador (ya ha
    /// leído el Markup de «volviendo»), deja que FichaNoEncontrada termine su lectura y suelta el cerrojo. Si la comprobación lee
    /// el DOM fuera del despachador, el render de «vacio» llega mientras está parada; si lo lee dentro, el render tiene que
    /// esperar a que termine.
    /// </summary>
    private async Task NoEncontradaConUnRenderDuranteLaLecturaAsync(Func<IRenderedComponent<FichaCentroInbound>, Task> comprobar, bool renderDuranteLaLectura)
    {
        Preparar(centroNoVisible: true);
        var puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.PuertaAutorizados = puerta;
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        cut.Markup.Should().Contain("data-ficha-no-encontrada=\"volviendo\"", "FichaNoEncontrada sigue esperando su lectura");
        await cut.InvokeAsync(() => { }); // el despachador queda libre antes de empezar

        Thread? lector = null;
        Task comprobacion;
        using (new CerrojoDelAnalizador(Services))
        {
            comprobacion = Task.Factory.StartNew(
                () =>
                {
                    Volatile.Write(ref lector, Thread.CurrentThread);
                    return comprobar(cut);
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            SpinWait.SpinUntil(() => Volatile.Read(ref lector) is { } hilo && (hilo.ThreadState & ThreadState.WaitSleepJoin) != 0, Plazo)
                .Should().BeTrue("la comprobación tiene que quedar parada en el cerrojo del analizador con el Markup de «volviendo»");

            puerta.SetResult();
            SpinWait.SpinUntil(() => cut.Markup.Contains("data-ficha-no-encontrada=\"vacio\""), renderDuranteLaLectura ? Plazo : TimeSpan.FromSeconds(1))
                .Should().Be(renderDuranteLaLectura, renderDuranteLaLectura
                    ? "fuera del despachador nada impide el render de «vacio» mientras la lectura está parada"
                    : "dentro del despachador el render de «vacio» espera a que termine la comprobación");
        }

        await comprobacion;
    }

    [Fact]
    public async Task La_espera_de_ficha_no_encontrada_no_se_queda_con_el_DOM_de_un_render_anterior()
    {
        // Las comprobaciones de FichaNoEncontradaAsync corren en el despachador: el render de «vacio» no puede caer en medio.
        await NoEncontradaConUnRenderDuranteLaLecturaAsync(FichaNoEncontradaAsync, renderDuranteLaLectura: false);
    }

    [Fact]
    public async Task Leer_el_DOM_fuera_del_despachador_con_un_render_pendiente_deja_la_espera_con_el_DOM_viejo()
    {
        // Sensibilidad de la provocación: la forma anterior de los dos tests de ficha no encontrada (un FindAll desde el hilo
        // del test antes de esperar) reproduce el fallo de #2330 cada vez. Si una versión de bUnit sincroniza su caché del DOM,
        // este test falla y la regla de FichaNoEncontradaAsync puede revisarse.
        var fallo = await FluentActions.Awaiting(() => NoEncontradaConUnRenderDuranteLaLecturaAsync(
                cut =>
                {
                    cut.FindAll("[role=tab]").Should().BeEmpty();
                    return cut.WaitForAssertionAsync(() => cut.FindAll("[data-ficha-no-encontrada=vacio]").Should().ContainSingle(), TimeSpan.FromMilliseconds(500));
                },
                renderDuranteLaLectura: true))
            .Should().ThrowAsync<Bunit.Extensions.WaitForHelpers.WaitForFailedException>();
        fallo.Which.InnerException!.Message.Should().Contain("the collection is empty");
    }

    // ---------------------------------------------------------------- Centros (entrada de menú)

    [Fact]
    public async Task El_listado_de_Centros_no_anuncia_un_vacio_durante_la_carga_ni_tras_un_fallo_y_permite_reintentar()
    {
        Preparar(contratos: Contrato());
        var carga = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.PrimeraCargaContratos = carga;
        var cut = Render<CentrosInbound>();

        cut.Find(".esqueleto-lista[aria-busy=true]");
        cut.Markup.Should().NotContain("Todavía no hay Centros con contratos de acceso");
        carga.SetException(new InvalidOperationException("Fallo de lectura"));

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("No se pudieron cargar los Centros"), Plazo);
        cut.Markup.Should().NotContain("Todavía no hay Centros con contratos de acceso");
        cut.FindAll(".esqueleto-lista, table").Should().BeEmpty();
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs());

        await CargadaAsync(cut);
        cut.Find($"a[href='/inbound/centros/{CentroId}']").TextContent.Should().Contain("Planta Zaragoza Norte");
        cut.Markup.Should().NotContain("No se pudieron cargar los Centros");
    }

    [Fact]
    public async Task El_listado_de_Centros_agrupa_los_contratos_y_abre_la_ficha()
    {
        Preparar(contratos: [Contrato(), Contrato(EstadoContratoAcceso.Finalizado)]);

        var cut = await CargadaAsync(Render<CentrosInbound>());

        cut.Markup.Should().Contain("Planta Zaragoza Norte").And.Contain("Logística Delta Sur S.A.");
        cut.Find($"a[href='/inbound/centros/{CentroId}']").Should().NotBeNull();
        cut.Find("tbody tr").TextContent.Should().Contain("1 con contrato activo");
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, false, "Con contrato activo", true, null)]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, false, "Por revisar", false, "1 contrato sin vincular")]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, true, "Por revisar", false, "1 contrato espera a la Empresa contratista")]
    [InlineData(EstadoContratoAcceso.Suspendido, true, "Por revisar", false, "1 contrato suspendido")]
    [InlineData(EstadoContratoAcceso.Finalizado, false, "Sin contrato activo", false, null)]
    public async Task Cada_Centro_del_listado_dice_su_estado_y_el_motivo(
        EstadoContratoAcceso estado, bool vinculado, string rotulo, bool correcto, string? motivo)
    {
        Preparar(contratos: Contrato(estado) with { Vinculado = vinculado });

        var cut = await CargadaAsync(Render<CentrosInbound>());

        var fila = cut.FindComponent<CaeManager.Web.Components.DesignSystem.EstadoFila>().Instance;
        fila.Texto.Should().Be(rotulo);
        fila.Correcto.Should().Be(correcto);
        fila.Motivo.Should().Be(motivo);
    }

    [Fact]
    public async Task El_listado_de_Centros_filtra_por_texto_y_la_fila_abre_la_ficha()
    {
        Preparar(contratos: Contrato());
        var cut = await CargadaAsync(Render<CentrosInbound>());
        var buscador = cut.Find("input[data-filtro-pantalla]");

        await buscador.InputAsync(new ChangeEventArgs { Value = "no existe" });
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Ningún Centro con estos filtros"), Plazo);

        await cut.Find("button.limpiar-filtros-barra").ClickAsync(new MouseEventArgs());
        await cut.Find($"tr[data-centro='{CentroId}']").ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/centros/{CentroId}");
    }

    [Fact]
    public async Task El_general_cuenta_una_vez_y_conserva_las_filas_y_las_suspensiones_por_Empresa_contratista()
    {
        var activo = Contrato() with { ContratoGeneralId = ContratoId };
        var otraEmpresa = Guid.NewGuid();
        var suspendido = Contrato(EstadoContratoAcceso.Suspendido) with
        {
            Id = Guid.NewGuid(),
            EmpresaContratistaId = otraEmpresa,
            Participaciones = [activo.Participaciones.Single() with { Id = Guid.NewGuid(), EmpresaContratistaId = otraEmpresa }],
            ContratoGeneralId = ContratoId,
        };
        Preparar(contratos: [activo, suspendido, Contrato() with { Id = Guid.NewGuid() }]);

        var lista = await CargadaAsync(Render<CentrosInbound>());
        var fila = lista.Find($"tr[data-centro='{CentroId}']");
        var contratos = fila.QuerySelector("td[data-rotulo='Contratos']")!;
        contratos.TextContent.Trim().Should().StartWith("2").And.Contain("1 contrato general");
        fila.TextContent.Should().Contain("1 con contrato activo").And.Contain("Suspensiones (1)");

        var ficha = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        var pestana = ficha.FindAll("[role=tab]").First(t => t.TextContent.Contains("Empresas contratistas"));
        pestana.TextContent.Should().Contain("2 contratos");
        await pestana.ClickAsync(new MouseEventArgs());
        ficha.FindAll("tr[data-contrato]").Should().HaveCount(3);
        foreach (var id in new[] { activo.Id, suspendido.Id })
        {
            ficha.Find($"tr[data-contrato='{id}']").TextContent.Should().Contain("Contrato general");
            ficha.Find($"a[href='/inbound/contratos/{id}']").Should().NotBeNull();
        }
    }

    [Fact]
    public async Task El_listado_de_Centros_ordena_por_estado_y_cada_cifra_de_la_franja_ignora_el_filtro_de_estado()
    {
        var (almacen, zulu, bravo, charlie) = (Contrato() with { Id = Guid.NewGuid(), CentroId = Guid.NewGuid() },
            Contrato() with { Id = Guid.NewGuid(), CentroId = Guid.NewGuid(), VencidoSinCierre = true },
            Contrato(EstadoContratoAcceso.Finalizado) with { Id = Guid.NewGuid(), CentroId = Guid.NewGuid() },
            Contrato(EstadoContratoAcceso.Suspendido) with { Id = Guid.NewGuid(), CentroId = Guid.NewGuid() });
        Preparar(contratos: [almacen, zulu, bravo, charlie]);
        _mediador.Nombres[almacen.Id] = ("Almacén Norte", "Delta");
        _mediador.Nombres[zulu.Id] = ("Zulu Planta", "Delta");
        _mediador.Nombres[bravo.Id] = ("Bravo Nave", "Omega");
        _mediador.Nombres[charlie.Id] = ("Charlie", "Omega");
        var cut = await CargadaAsync(Render<CentrosInbound>());

        string[] Centros() => cut.FindAll("tbody tr td:first-child").Select(c => c.TextContent.Trim()).ToArray();
        IReadOnlyDictionary<string, int> Cifras() => cut.FindComponent<CaeManager.Web.Components.DesignSystem.FranjaEstado>().Instance.Recuentos!;
        var todas = new Dictionary<string, int> { ["PorRevisar"] = 2, ["ConContratoActivo"] = 1, ["SinContratoActivo"] = 1 };

        // Primero lo que pide trabajo y, dentro de cada estado, por nombre.
        Centros().Should().Equal("Charlie", "Zulu Planta", "Almacén Norte", "Bravo Nave");
        cut.Find($"tr[data-centro='{zulu.CentroId}']").TextContent.Should().Contain("1 contrato con el fin superado");
        Cifras().Should().BeEquivalentTo(todas);

        var franja = cut.FindComponent<CaeManager.Web.Components.DesignSystem.FranjaEstado>().Instance;
        await cut.InvokeAsync(() => franja.ValorChanged.InvokeAsync("PorRevisar"));
        Centros().Should().Equal("Charlie", "Zulu Planta");
        Cifras().Should().BeEquivalentTo(todas);

        await cut.InvokeAsync(() => franja.ValorChanged.InvokeAsync(null));
        await cut.FindAll(".pfb-disparador").First().ClickAsync(new MouseEventArgs());
        await cut.Find(".pfb-buscar").InputAsync(new ChangeEventArgs { Value = "meg" });
        cut.FindAll(".pfb-opcion").Should().ContainSingle().Which.TextContent.Should().Be("Omega");
        await cut.Find(".pfb-opcion").ClickAsync(new MouseEventArgs());
        Centros().Should().Equal("Charlie", "Bravo Nave");
        Cifras().Should().BeEquivalentTo(new Dictionary<string, int> { ["PorRevisar"] = 1, ["SinContratoActivo"] = 1 });
    }

    [Fact]
    public async Task El_listado_de_Centros_sin_contratos_lo_dice()
    {
        Preparar();

        var cut = await CargadaAsync(Render<CentrosInbound>());

        cut.Markup.Should().Contain("Todavía no hay Centros con contratos de acceso");
    }

    [Fact]
    public async Task Sin_permiso_de_alta_no_se_ofrece_crear_un_Centro()
    {
        Preparar();

        var cut = await CargadaAsync(Render<CentrosInbound>());

        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Crear Centro");
    }

    [Fact]
    public async Task Un_Centro_propio_se_ve_sin_contratos_y_no_se_presenta_como_de_un_Cliente()
    {
        Preparar(contratos: Contrato());
        var sinContrato = new CentroPropioDto(Guid.NewGuid(), "Almacén Sur");
        _mediador.Propios = new(true, [sinContrato, new(CentroId, "Planta Zaragoza Norte")]);

        var cut = await CargadaAsync(Render<CentrosInbound>());

        cut.FindAll("tbody tr").Should().HaveCount(2, "el que ya tiene contrato no se repite");
        cut.Find($"tr[data-centro='{sinContrato.Id}']").TextContent.Should().Contain("Almacén Sur").And.Contain("0 con contrato activo");
        cut.Find("table").TextContent.Should().NotContain("Logística Delta Sur S.A.");
    }

    [Fact]
    public async Task Crear_el_primer_Centro_lo_envia_sin_identificar_ninguna_Empresa_cierra_el_panel_y_lo_enseña()
    {
        Preparar();
        _mediador.Propios = new(true, []);
        var cut = await CargadaAsync(Render<CentrosInbound>());
        cut.Markup.Should().Contain("Crea el primer centro de tu organización");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Crear Centro").ClickAsync(new MouseEventArgs());
        var drawer = cut.FindComponent<CaeManager.Web.Features.Inbound.CentroInbound.Components.AltaCentroPropioDrawer>();
        await drawer.FindComponents<CaeManager.Web.Components.DesignSystem.CampoTexto>()[0].Find("input").InputAsync(new() { Value = "Nave norte" });
        _mediador.Propios = new(true, [new(Guid.NewGuid(), "Nave norte")]);

        await drawer.FindAll("button").Single(b => b.TextContent.Trim() == "Crear Centro").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.Find("tbody tr").TextContent.Should().Contain("Nave norte"), Plazo);
        _mediador.Altas.Should().ContainSingle().Which.Nombre.Should().Be("Nave norte");
        cut.FindComponents<CaeManager.Web.Features.Inbound.CentroInbound.Components.AltaCentroPropioDrawer>().Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Centro_recien_creado_se_ve_aunque_hubiera_un_filtro_puesto()
    {
        Preparar(contratos: Contrato());
        _mediador.Propios = new(true, []);
        var cut = await CargadaAsync(Render<CentrosInbound>());
        await cut.Find("input[data-filtro-pantalla]").InputAsync(new ChangeEventArgs { Value = "Zaragoza" });
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Crear Centro").ClickAsync(new MouseEventArgs());
        var drawer = cut.FindComponent<CaeManager.Web.Features.Inbound.CentroInbound.Components.AltaCentroPropioDrawer>();
        await drawer.FindComponents<CaeManager.Web.Components.DesignSystem.CampoTexto>()[0].Find("input").InputAsync(new() { Value = "Nave norte" });
        _mediador.Propios = new(true, [new(Guid.NewGuid(), "Nave norte")]);

        await drawer.FindAll("button").Single(b => b.TextContent.Trim() == "Crear Centro").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.FindAll("tbody tr").Should().HaveCount(2), Plazo);
        cut.Find("table").TextContent.Should().Contain("Nave norte");
    }

    [Fact]
    public async Task Un_alta_rechazada_conserva_lo_escrito_y_dice_por_que()
    {
        Preparar();
        _mediador.Propios = new(true, []);
        _mediador.RespuestaAlta = Result.Fallo<Guid>(CentroPropioErrores.NombreDuplicado);
        var cut = await CargadaAsync(Render<CentrosInbound>());
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Crear Centro").ClickAsync(new MouseEventArgs());
        var drawer = cut.FindComponent<CaeManager.Web.Features.Inbound.CentroInbound.Components.AltaCentroPropioDrawer>();
        await drawer.FindComponents<CaeManager.Web.Components.DesignSystem.CampoTexto>()[0].Find("input").InputAsync(new() { Value = "Nave norte" });

        await drawer.FindAll("button").Single(b => b.TextContent.Trim() == "Crear Centro").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => drawer.Markup.Should().Contain("Tu organización ya tiene un centro con este nombre."), Plazo);
        drawer.FindComponents<CaeManager.Web.Components.DesignSystem.CampoTexto>()[0].Instance.Valor.Should().Be("Nave norte");
    }

    // ---------------------------------------------------------------- Alineación con Outbound: cabecera sin antetítulo y barra compartida

    [Fact]
    public async Task El_listado_de_Centros_usa_la_cabecera_sin_antetitulo()
    {
        Preparar(contratos: [Contrato()]);

        var cut = await CargadaAsync(Render<CentrosInbound>());

        cut.Find("h1").TextContent.Should().Contain("Mis centros");
        cut.Find("table.tabla-datos").GetAttribute("aria-label").Should().Be("Mis centros", "el nombre accesible de la tabla es el mismo que el del título");
        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty("el grupo del menú ya está en las migas: Outbound tampoco pone antetítulo");
    }

    [Fact]
    public async Task El_listado_de_Centros_rotula_las_celdas_que_en_ficha_se_quedan_sin_cabecera()
    {
        Preparar(contratos: [Contrato()]);

        var cut = await CargadaAsync(Render<CentrosInbound>());

        var cabeceras = cut.FindAll("table.cen-tabla thead th").Select(th => th.TextContent.Trim()).ToArray();
        cut.FindAll("table.cen-tabla tbody tr:first-child td[data-rotulo]").Select(td => td.GetAttribute("data-rotulo"))
            .Should().Equal([cabeceras[1], cabeceras[2], cabeceras[3]]);
        cut.Find("table.cen-tabla tbody tr:first-child td.cen-ficha").QuerySelector("button").Should().NotBeNull();
    }

}
