using CaeManager.Application.Centros.Queries.ObtenerDocumentacionExigidaDeCliente;
using CaeManager.Application.Clientes.Commands.EliminarCliente;
using CaeManager.Application.Clientes.Commands.RestaurarCliente;
using CaeManager.Web.Components.Layout;
using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Contactos.Queries.ObtenerAgendaContactos;
using CaeManager.Application.Blindaje42.Commands.SolicitarCertificacionTgss;
using CaeManager.Application.Blindaje42.Queries.ObtenerBlindajeEmpresasDeCliente;
using CaeManager.Application.Blindaje42.Queries.ObtenerHistorialCertificacionesTgss;
using CaeManager.Web.Features.Blindaje42.Components;
using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerCentros;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Application.Empresas.Queries.ObtenerEfectoBajaEmpresas;
using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Clientes.Queries.ObtenerEmpresasDeCliente;
using CaeManager.Application.Clientes.Queries.ObtenerPlataformaCaeCliente;
using CaeManager.Application.Clientes.Queries.ObtenerResumenCliente;
using CaeManager.Application.Clientes.Queries.ObtenerSubcontratasDeCliente;
using CaeManager.Application.Clientes.Queries.ObtenerSubcontratasConCentrosDeCliente;
using CaeManager.Application.Common;
using CaeManager.Application.TiposDocumento.Commands.EstablecerToleranciaClienteEmpresarial;
using CaeManager.Application.TiposDocumento.Queries.ObtenerToleranciasClienteEmpresarial;
using CaeManager.Application.Usuarios.Queries.ObtenerOperadoresCaeDeMiTenant;
using CaeManager.Application.Usuarios.Queries.ObtenerPersonasConCartera;
using CaeManager.Domain.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Clientes.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Cliente 360, página (<see cref="ClienteDetalle"/>): tarjeta de identidad compartida con fracción de Centros,
/// pestañas con la activa en <c>?pestana=</c>, filas
/// que enlazan a la página 360 de cada entidad y abren su panel con el botón
/// 360, y el error indistinguible de «no existe» / «fuera de alcance».
/// Prueban efectos (qué se ve, qué consultas salen, qué panel queda abierto,
/// a qué URL se va); bUnit no evalúa CSS.
///
/// <para>
/// Centros, Empresas y Subcontratas conservan sus listas. Documentación
/// (los documentos que el Cliente exige) se prueba en <c>Cliente360DocumentacionTests</c>.
/// </para>
/// </summary>
public partial class Cliente360PaginaTests : BunitContext
{
    /// <summary>Tope de centros que pinta la página (ClienteDetalle.MaximoCentros, interno).</summary>
    private const int MaximoCentros = 200;

    private static readonly DateTime Alta = new(2019, 3, 4, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>BotonCopiar importa ./js/clipboard.js; Pestanas enfoca por interop.</summary>
    public Cliente360PaginaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    private sealed class MediatorFalso : IMediator
    {
        public Dictionary<Guid, ClienteDetalleDto> Detalles { get; } = [];
        public Dictionary<Guid, ResumenClienteDto> Resumenes { get; } = [];
        public List<CentroListaDto> Centros { get; } = [];

        /// <summary>Total que declara la consulta; null = los que devuelve.</summary>
        public int? TotalCentros { get; set; }

        public List<EmpresaDeClienteDto> Empresas { get; } = [];

        /// <summary>Respuestas por Cliente empresarial; sin entrada, las de <see cref="Empresas"/> y <see cref="Centros"/>.</summary>
        public Dictionary<Guid, List<EmpresaDeClienteDto>> EmpresasPorCliente { get; } = [];
        public Dictionary<Guid, List<CentroListaDto>> CentrosPorCliente { get; } = [];
        public List<SubcontrataDeClienteDto> Subcontratas { get; } = [];
        public List<ContactoAgendaDto> Contactos { get; } = [];
        public List<BlindajeEmpresaDto> Certificaciones { get; } = [];
        public List<SolicitudCertificacionTgssDto> HistorialCertificaciones { get; } = [];

        /// <summary>Los bloqueos de acceso visibles (la consulta sin Centro): la página se queda con los de su Cliente empresarial.</summary>
        public List<DocumentacionBloqueantePendienteDto> Bloqueos { get; } = [];
        public bool FallaDetalle { get; set; }
        public bool FallaLecturaBloqueos { get; set; }
        public bool FallanLosRecuentos { get; set; }
        public bool FallaLecturaGestorCae { get; set; }

        /// <summary>Si tiene valor, la lectura de la fila «Gestor CAE» no responde hasta que se complete.</summary>
        public Task? GestorCaePendiente { get; set; }

        public ListaSegura<object> Enviadas { get; } = [];

        /// <summary>Lo que ocurre en el servidor al guardar una tolerancia (p. ej. que los bloqueos cambien).</summary>
        public Action? AlGuardarTolerancia { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (request is ObtenerPersonasConCarteraQuery && GestorCaePendiente is { } gestor)
                await gestor;
            return (TResponse)Responder(request)!;
        }

        public Result ResultadoBaja { get; set; } = Result.Exito();
        public Result ResultadoRestaurar { get; set; } = Result.Exito();
        public bool LanzarAlRestaurar { get; set; }

        private object? Responder(object request) => request switch
        {
            EliminarClienteCommand => ResultadoBaja,
            ObtenerEfectoBajaEmpresasQuery => new EfectoBajaEmpresasDto([], [], false, false),
            RestaurarClienteCommand => LanzarAlRestaurar ? throw new InvalidOperationException("Fallo simulado") : ResultadoRestaurar,
            ObtenerClientePorIdQuery q => FallaDetalle
                ? throw new InvalidOperationException("Fallo de cabecera") : Detalles.GetValueOrDefault(q.Id),
            ObtenerResumenClienteQuery q => Resumenes.GetValueOrDefault(q.ClienteId),
            // Documentación exigida: sin requisitos, la ficha no pinta contador (un fallo de lectura ahora avisa con un aviso).
            ObtenerDocumentacionExigidaDeClienteQuery => FallanLosRecuentos ? throw new InvalidOperationException("Fallo de recuento") : null,
            ObtenerCentrosQuery q when q.ClienteId is { } c && CentrosPorCliente.TryGetValue(c, out var propios) =>
                new ResultadoPaginado<CentroListaDto>(propios, propios.Count, 1, MaximoCentros),
            ObtenerCentrosQuery => new ResultadoPaginado<CentroListaDto>(
                Centros, TotalCentros ?? Centros.Count, 1, MaximoCentros),
            ObtenerEmpresasDeClienteQuery q when EmpresasPorCliente.TryGetValue(q.ClienteId, out var propias) => propias,
            ObtenerEmpresasDeClienteQuery => Empresas,
            ObtenerSubcontratasDeClienteQuery => Subcontratas,
            ObtenerAgendaContactosQuery => FallanLosRecuentos ? throw new InvalidOperationException("Fallo de recuento") : (IReadOnlyList<ContactoAgendaDto>)Contactos.ToList(),
            ObtenerBlindajeEmpresasDeClienteQuery => Certificaciones,
            ObtenerHistorialCertificacionesTgssQuery => HistorialCertificaciones,
            SolicitarCertificacionTgssCommand => Result.Exito(Guid.NewGuid()),
            ObtenerDocumentacionBloqueantePendienteQuery => FallaLecturaBloqueos
                ? throw new InvalidOperationException("Fallo de lectura de bloqueos")
                : (IReadOnlyList<DocumentacionBloqueantePendienteDto>)Bloqueos.ToList(),
            ObtenerToleranciasClienteEmpresarialQuery => (IReadOnlyList<ToleranciaTipoDocumentoDto>)
                [new ToleranciaTipoDocumentoDto(Guid.NewGuid(), "Formación PRL", AmbitoAplicacion.Trabajador, 0)],
            EstablecerToleranciaClienteEmpresarialCommand => GuardarTolerancia(),
            // La caja «Plataforma CAE» del lateral (CajaPlataformaCaeClienteTests la prueba aparte): sin registrar.
            ObtenerPlataformaCaeClienteQuery => new PlataformaCaeClienteDto(false, null, null, null),
            // Fila «Gestor CAE»: sin carteras, no se pinta (la prueban GestorCaeClienteTests).
            ObtenerPersonasConCarteraQuery => FallaLecturaGestorCae
                ? throw new InvalidOperationException("Simula la colisión sobre el DbContext del circuito.")
                : (IReadOnlyList<CarterasDeOperacion>)[],
            ObtenerOperadoresCaeDeMiTenantQuery => (IReadOnlyList<CarterasDeOperacion>)[],
            _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
        };

        private Result GuardarTolerancia()
        {
            AlGuardarTolerancia?.Invoke();
            return Result.Exito();
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class UsuarioActualFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(Roles.GestorCae);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Roles.GestorCae);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class TenantActivo : ITenantActual
    {
        public Guid? TenantId { get; } = Guid.NewGuid();
    }

    private MediatorFalso Registrar(MediatorFalso mediador, string rol = Roles.GestorCae)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddSingleton(TimeProvider.System);
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ITenantActual>(_ => new TenantActivo());
        Services.AddScoped<ICurrentUserService>(_ => new UsuarioActualFalso());
        Services.AddLocalization();
        this.ConRolDeEscritura(rol);
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        return mediador;
    }

    private IRenderedComponent<ClienteDetalle> Renderizar(Guid id, string? consulta = null)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"clientes/{id}{consulta}");
        var cut = Render<ClienteDetalle>(p => p.Add(x => x.ClienteId, id));
        cut.WaitForAssertion(() => cut.FindAll("h1, .estado-vacio").Should().NotBeEmpty());
        return cut;
    }

    /// <summary>Un cliente «Refrielectric S.A.» con 3 centros y 42 trabajadores, sin centros ni relaciones.</summary>
    private static (Guid Id, MediatorFalso Mediador) ClienteBase(bool critico = false, string? notas = null)
    {
        var id = Guid.NewGuid();
        var mediador = new MediatorFalso();
        mediador.Detalles[id] = new ClienteDetalleDto(id, "Refrielectric S.A.", "A-48.220.917", critico, notas, Alta, null, Guid.NewGuid(), NotaInternaVisible: true);
        mediador.Resumenes[id] = new ResumenClienteDto(id, "Refrielectric S.A.", "A-48.220.917", critico, Alta, null, 3, 42);
        return (id, mediador);
    }

    private static IncidenciaCentroDto Incidencia(EstadoDocumento estado) =>
        new("Seguro RC", AmbitoCausa.Empresa, estado, null, null, null);

    private static CentroListaDto Centro(
        string nombre, EstadoCentro estado, int vencidas = 0, int proximas = 0, int? cumplimiento = 80,
        string empresa = "Ibertec GmbH") =>
        new(Guid.NewGuid(), nombre, null, Guid.NewGuid(), "Refrielectric S.A.", Guid.NewGuid(), empresa,
            estado, cumplimiento,
            new RecuentosCentroDto(
                Enumerable.Range(0, vencidas).Select(_ => Incidencia(EstadoDocumento.Vencido)).ToList(),
                Enumerable.Range(0, proximas).Select(_ => Incidencia(EstadoDocumento.Proximo)).ToList()));

    private static DocumentacionBloqueantePendienteDto Bloqueo(Guid clienteEmpresarialId, string centro, Guid trabajadorId, string trabajador) =>
        new(Guid.NewGuid(), centro, trabajadorId, trabajador, Guid.NewGuid(), "Formación PRL", ClienteId: clienteEmpresarialId);

    private static List<string> Textos(IEnumerable<IElement> elementos) =>
        elementos.Select(e => e.TextContent.Trim()).ToList();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void El_bloqueo_de_plataforma_se_dice_una_sola_vez_en_la_fila(int cantidad)
    {
        var (id, mediador) = ClienteBase();
        var centro = Centro("Centro solo plataforma", EstadoCentro.Bloqueado) with
        {
            Recuentos = new RecuentosCentroDto(
                Enumerable.Range(0, cantidad).Select(_ => new IncidenciaCentroDto("Acceso denegado", AmbitoCausa.Empresa, null, null, null, null)).ToList(), [])
        };
        mediador.Centros.Add(centro);
        Registrar(mediador);
        var cut = Renderizar(id);
        // 2026-11-08 (petición de Chris): ningún aviso se repite en la misma fila. La pastilla de estado ya dice
        // «Bloqueo de la plataforma CAE», así que el rótulo junto al nombre no se pinta.
        cut.FindAll(".fila-relacion-titulo .cliente360-bloqueo-plataforma").Should().BeEmpty();
        cut.Find(".fila-relacion-estado").TextContent.Trim().Should().Be("Bloqueo de la plataforma CAE");
        cut.Find("li.fila-relacion").TextContent.Split("Bloqueo de la plataforma CAE").Should().HaveCount(2, "se dice exactamente una vez");
        // Z5-2: el rótulo no convive con «Todo validado»; el texto de la fila nombra el bloqueo (maqueta 21-10).
        cut.Find(".fila-relacion-detalle").TextContent.Should().Be(
            "Empresas: Ibertec GmbH" + (cantidad == 1 ? "1 documento bloquea el acceso" : "2 documentos bloquean el acceso"));
        cut.Find(".fila-relacion").TextContent.Should().NotContain("Todo validado").And.NotContain("bloqueado por la plataforma");
    }

    [Fact]
    public void La_franja_conserva_el_estado_seleccionado_sin_coincidencias()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.Add(Centro("Centro vigente", EstadoCentro.Vigente));
        Registrar(mediador);
        var cut = Renderizar(id, "?estado=Bloqueado&q=Centro&extra=conservar");
        var filtro = cut.Find(".franja-estado [data-estado=Bloqueado]");
        filtro.GetAttribute("aria-pressed").Should().Be("true");
        filtro.QuerySelector(".franja-estado-recuento")!.TextContent.Should().Be("0");
        cut.FindAll(".fila-relacion").Should().BeEmpty();
        Services.GetRequiredService<NavigationManager>().Uri.Should().Contain("q=Centro").And.Contain("extra=conservar");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_baja_pide_confirmacion_y_respeta_el_resultado_del_servidor(bool exito)
    {
        var (id, mediador) = ClienteBase();
        if (!exito) mediador.ResultadoBaja = Result.Fallo(Error.Crear("Centros", "Hay Centros activos."));
        Registrar(mediador);
        var cut = Renderizar(id);
        await cut.Find(".menu-acciones-disparador").ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitem]").Single(b => b.TextContent.Trim() == "Dar de baja").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EliminarClienteCommand>().Should().BeEmpty();
        cut.Find("[role=dialog]").TextContent.Should().Contain("Refrielectric S.A.");
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Dar de baja").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EliminarClienteCommand>().Should().ContainSingle(q => q.Id == id);
        if (exito)
            Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/clientes");
        else
        {
            Services.GetRequiredService<NavigationManager>().Uri.Should().Contain(id.ToString());
            cut.Find("[role=alert]").TextContent.Should().Contain("Hay Centros activos.");
        }
    }

    // ── Cabecera ──────────────────────────────────────────────────────────

    [Fact]
    public void La_cabecera_en_tarjeta_pinta_identidad_CIF_y_recuentos_sin_anillo_si_no_hay_centros()
    {
        var (id, mediador) = ClienteBase(critico: true);
        Registrar(mediador);

        var cut = Renderizar(id);

        var cabecera = cut.Find("[data-pieza=cabecera-identidad]");
        cabecera.QuerySelector("h1")!.TextContent.Trim().Should().Be("Refrielectric S.A.");
        cabecera.QuerySelector(".cabecera-identidad-kicker")!.TextContent.Trim().Should().Be("Cliente",
            "Cliente 360 TALVEG del 17-10 lleva «Cliente» sobre el nombre (en pantalla el Cliente empresarial se rotula «Cliente»)");
        cabecera.QuerySelector(".cabecera-identidad-datos")!.TextContent.Should()
            .Contain("CIF A-48.220.917").And.Contain("3 centros · 42 trabajadores");
        cabecera.QuerySelector(".cabecera-identidad-datos button")
            .Should().NotBeNull("el CIF se copia con BotonCopiar");
        Textos(cabecera.QuerySelectorAll(".cabecera-identidad-titular .badge")).Should().Equal(["Crítico"]);
        cut.FindAll(".anillo-cumplimiento, [class*='anillo']").Should().BeEmpty(
            "sin Centros no hay un universo de gestión CAE que medir");
    }

    /// <summary>
    /// Hallazgo de Codex (#810, ronda 2): el alta permite un Cliente empresarial
    /// sin CIF, y la Empresa de una relación también puede no tenerlo. Ni «CIF»
    /// con el valor vacío ni un botón de copiar sin nada que copiar; en la fila
    /// de relación, «—», como en Empresa 360.
    /// </summary>
    [Fact]
    public void Sin_CIF_no_se_pinta_la_etiqueta_ni_el_boton_de_copiar()
    {
        var (id, mediador) = ClienteBase();
        // ClienteDetalleDto.Cif es string, pero el handler proyecta Empresa.Cif (string?)
        // con «!»: en ejecución llega null. Se reproduce ese valor.
        mediador.Detalles[id] = mediador.Detalles[id] with { Cif = null! };
        mediador.Empresas.Add(new EmpresaDeClienteDto(Guid.NewGuid(), "Ibertec GmbH", null));
        mediador.Empresas.Add(new EmpresaDeClienteDto(Guid.NewGuid(), "Otra contratista", null));
        Registrar(mediador);

        var cut = Renderizar(id, "?pestana=empresas");

        var meta = cut.Find(".cabecera-identidad-datos");
        // Barrera: la entradilla ya tiene los recuentos; si no, la ausencia sería verde vacío.
        meta.TextContent.Trim().Should().StartWith("3 centros · 42 trabajadores");
        meta.TextContent.Should().NotContain("CIF");
        meta.QuerySelector("button").Should().BeNull("no hay CIF que copiar");
        cut.Find(".fila-relacion-detalle").TextContent.Trim().Should().Be("—");
    }

    [Fact]
    public void Un_cliente_no_critico_no_pinta_el_badge()
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.FindAll(".cabecera-identidad-titular .badge").Should().BeEmpty("solo un Cliente empresarial crítico lleva la marca");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void La_cabecera_conserva_la_identidad_del_Cliente_empresarial_sin_anadir_Empresas_participantes(int cantidad)
    {
        var (id, mediador) = ClienteBase();
        var nombres = new[] { "Ibertec GmbH", "Montajes Ebro S.L." };
        mediador.Empresas.AddRange(nombres.Take(cantidad)
            .Select(nombre => new EmpresaDeClienteDto(Guid.NewGuid(), nombre, null)));
        Registrar(mediador);

        var cut = Renderizar(id);

        // La carga de Empresas debe haber terminado: una ausencia durante la carga no prueba el caso de varias.
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerSubcontratasDeClienteQuery>().Should().ContainSingle());
        var datos = cut.Find(".cabecera-identidad-datos").TextContent;
        datos.Should().NotContain(nombres[0]).And.NotContain(nombres[1]);
    }

    [Fact]
    public void La_tarjeta_de_cabecera_conserva_las_ranuras_y_un_solo_titulo()
    {
        var (id, mediador) = ClienteBase(critico: true);
        Registrar(mediador);

        var cut = Renderizar(id);

        var cabecera = cut.Find("header.cabecera-identidad[data-pieza=cabecera-identidad]");
        cabecera.ClassList.Should().Contain("velo-cumplimiento");
        cut.FindAll(".cabecera-pagina").Should().BeEmpty();
        cut.FindAll("h1").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Refrielectric S.A.");
        cabecera.QuerySelector(".cabecera-identidad-titular h1 + .badge")!.TextContent.Should().Be("Crítico");
        cabecera.QuerySelector(".cabecera-identidad-datos")!.TextContent.Should()
            .Contain("CIF A-48.220.917").And.Contain("3 centros · 42 trabajadores");
        cabecera.QuerySelector(".cabecera-identidad-acciones .menu-acciones-disparador")!
            .GetAttribute("aria-label").Should().Be("Más acciones");
    }

    // ── Sin indicadores por Centro en la cabecera (Chris, 2026-10-18) ─────

    /// <summary>
    /// Decisión de Chris (2026-10-18, regla 8 de LEEME-AUTORIDAD): la cabecera de Cliente 360 ya no lleva la fila de indicadores
    /// por Centro (bloqueos de plataforma, vencidos, próximos, Trabajadores bloqueados). Lo que la fila decía sigue en la fila de
    /// cada Centro (motivos) y en la pastilla del peor estado; aquí se fija que no vuelve y que lo que sobrevive sigue.
    /// </summary>
    [Fact]
    public void La_cabecera_no_pinta_indicadores_por_Centro_y_los_motivos_siguen_en_la_fila_de_cada_Centro()
    {
        var (id, mediador) = ClienteBase();
        var barakaldo = Centro("Planta Barakaldo", EstadoCentro.Bloqueado, vencidas: 2, empresa: "Montajes Ebro S.L.");
        mediador.Centros.AddRange([
            barakaldo,
            Centro("Almacén Getafe", EstadoCentro.Vencido, vencidas: 1, proximas: 1),
            Centro("Oficinas Bilbao", EstadoCentro.Vigente)]);
        mediador.Bloqueos.Add(Bloqueo(id, "Planta Barakaldo", Guid.NewGuid(), "Juan Pérez") with { CentroId = barakaldo.Id });
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.FindAll(".cliente360-indicadores, .cliente360-indicador-boton, [data-indicador]").Should().BeEmpty();
        cut.Find(".cabecera-identidad-datos").QuerySelectorAll(".ventana-contexto, button:not(.boton-copiar)").Should().BeEmpty(
            "la cabecera solo lleva CIF copiable, recuentos y peor estado: ni ventanas de contexto ni botones de indicador");
        cut.Find(".cabecera-identidad-datos").TextContent.Should().NotContain("Bloqueo de la plataforma CAE en")
            .And.NotContain("centros con vencidos").And.NotContain("trabajador bloqueado");
        // Lo que sobrevive: el peor estado y los motivos por Centro, en la fila.
        cut.Find(".cabecera-identidad-datos [data-peor-estado]").TextContent.Trim()
            .Should().Be(Features.Centros.EstadoCentroUi.Texto(EstadoCentro.Bloqueado, null));
        Textos(cut.FindAll("li.fila-relacion .cliente360-linea-detalle")).Should().Contain(l => l.Contains("2 vencidos") && l.Contains("1 trabajador bloqueado"));
    }

    /// <summary>
    /// La tolerancia cambia el resultado de la regla de acceso: tras guardarla, la lectura de bloqueos se repite y el motivo
    /// «1 trabajador bloqueado» desaparece de la fila del Centro (sin recargar la página).
    /// </summary>
    [Fact]
    public async Task Guardar_una_tolerancia_refresca_el_motivo_de_Trabajadores_bloqueados_de_la_fila()
    {
        var (id, mediador) = ClienteBase();
        var getafe = Centro("Almacén Getafe", EstadoCentro.Faltante, vencidas: 1);
        mediador.Centros.Add(getafe);
        mediador.Bloqueos.Add(Bloqueo(id, "Almacén Getafe", Guid.NewGuid(), "Juan Pérez") with { CentroId = getafe.Id });
        mediador.AlGuardarTolerancia = mediador.Bloqueos.Clear;
        Registrar(mediador);
        var cut = Renderizar(id);
        cut.Find("li.fila-relacion").TextContent.Should().Contain("1 trabajador bloqueado");

        // Maqueta 17-10: la tolerancia se abre desde «Editar →» de la tarjeta de la pestaña Ficha, o desde el menú «⋯».
        await cut.InvokeAsync(() => cut.Find(".menu-acciones-disparador").Click());
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Tolerancia de documentos").Click());
        cut.WaitForAssertion(() => cut.FindAll("select").Should().NotBeEmpty());
        cut.FindAll("select")[0].Change("30");
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Guardar").Click());

        cut.WaitForAssertion(() => cut.Find("li.fila-relacion").TextContent.Should().NotContain("trabajador bloqueado"));
    }

    [Fact]
    public void Si_falla_la_lectura_del_Gestor_CAE_la_pagina_sigue_viva_y_cambia_de_pestana()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.Add(Centro("Planta Barakaldo", EstadoCentro.Bloqueado));
        mediador.Empresas.Add(new EmpresaDeClienteDto(Guid.NewGuid(), "Ibertec GmbH", "B-12345678"));
        mediador.Empresas.Add(new EmpresaDeClienteDto(Guid.NewGuid(), "Otra contratista", null));
        mediador.FallaLecturaGestorCae = true;
        Registrar(mediador);

        var cut = Renderizar(id, "?pestana=empresas");

        cut.WaitForAssertion(() => cut.Find(".gestor-cae-cliente-error").TextContent.Should().Be("No pudimos cargarlo"));
        mediador.Enviadas.OfType<ObtenerPersonasConCarteraQuery>().Should().ContainSingle("control: la lectura que falla se lanzó");
        cut.Find("h1").TextContent.Should().Contain("Refrielectric S.A.", "el fallo se queda en la fila: no sube a LimiteDeErrores");

        cut.FindAll("[role=tab]").First(t => t.TextContent.Trim().StartsWith("Centros", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() => cut.Find(".pestanas-boton-activa").TextContent.Should().Contain("Centros"));
    }

    /// <summary>
    /// La caja «Plataforma CAE» comparte el DbContext del circuito con la página: no lee hasta que terminan la cadena
    /// de la página y, detrás, la fila «Gestor CAE». En paralelo fallaría con «A second operation was started on this
    /// context», de forma intermitente.
    /// </summary>
    [Fact]
    public async Task La_caja_Plataforma_CAE_lee_despues_de_la_cadena_y_de_la_fila_Gestor_CAE()
    {
        var (id, mediador) = ClienteBase();
        var gestor = new TaskCompletionSource();
        mediador.GestorCaePendiente = gestor.Task;
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerPersonasConCarteraQuery>().Should().ContainSingle());
        mediador.Enviadas.OfType<ObtenerPlataformaCaeClienteQuery>().Should().BeEmpty(
            "la fila «Gestor CAE» sigue leyendo: la caja espera su turno");

        await cut.InvokeAsync(gestor.SetResult);

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerPlataformaCaeClienteQuery>().Should().ContainSingle());
        var orden = mediador.Enviadas.Select(e => e.GetType()).ToList();
        var plataforma = orden.IndexOf(typeof(ObtenerPlataformaCaeClienteQuery));
        plataforma.Should().BeGreaterThan(orden.IndexOf(typeof(ObtenerPersonasConCarteraQuery)));
        plataforma.Should().BeGreaterThan(orden.LastIndexOf(typeof(ObtenerSubcontratasDeClienteQuery)),
            "la cadena de la página ya terminó");
        plataforma.Should().BeGreaterThan(orden.LastIndexOf(typeof(ObtenerCentrosQuery)));
    }

    /// <summary>
    /// Navegar de /clientes/A a /clientes/B reutiliza el componente (Blazor
    /// solo cambia el parámetro): cabecera, centros y relaciones deben ser los
    /// de B, sin restos de A.
    /// </summary>
    [Fact]
    public void Cambiar_de_Cliente_sin_recrear_la_pagina_no_arrastra_nada_del_anterior()
    {
        var (idA, mediador) = ClienteBase();
        mediador.CentrosPorCliente[idA] = [Centro("Planta Barakaldo", EstadoCentro.Bloqueado)];
        mediador.EmpresasPorCliente[idA] = [new EmpresaDeClienteDto(Guid.NewGuid(), "Ibertec GmbH", "B-12345678")];
        var idB = Guid.NewGuid();
        mediador.Detalles[idB] = new ClienteDetalleDto(idB, "Aislamientos Nervión S.L.", "B-99.000.111", false, null, Alta, null, Guid.NewGuid());
        mediador.Resumenes[idB] = new ResumenClienteDto(idB, "Aislamientos Nervión S.L.", "B-99.000.111", false, Alta, null, 1, 7);
        mediador.CentrosPorCliente[idB] = [Centro("Nave logística Tudela", EstadoCentro.Vigente, empresa: "Montajes Ebro S.L.")];
        mediador.EmpresasPorCliente[idB] = [new EmpresaDeClienteDto(Guid.NewGuid(), "Montajes Ebro S.L.", "B-50111222")];
        mediador.EmpresasPorCliente[idA].Add(new EmpresaDeClienteDto(Guid.NewGuid(), "Segunda contratista A", null));
        mediador.EmpresasPorCliente[idB].Add(new EmpresaDeClienteDto(Guid.NewGuid(), "Segunda contratista B", null));
        Registrar(mediador);
        var cut = Renderizar(idA, "?pestana=empresas");
        cut.WaitForAssertion(() => cut.Find(".fila-relacion-nombre").TextContent.Should().Contain("Ibertec GmbH"));

        Services.GetRequiredService<NavigationManager>().NavigateTo($"clientes/{idB}?pestana=empresas");
        cut.Render(p => p.Add(x => x.ClienteId, idB));

        cut.WaitForAssertion(() => cut.Find("h1").TextContent.Should().Contain("Aislamientos Nervión S.L."));
        cut.WaitForAssertion(() => cut.FindAll(".fila-relacion-nombre").Select(a => a.TextContent.Trim())
            .Should().Equal(["Montajes Ebro S.L.", "Segunda contratista B"]));
        mediador.Enviadas.OfType<ObtenerEmpresasDeClienteQuery>().Should().Contain(new ObtenerEmpresasDeClienteQuery(idB));
        cut.Markup.Should().NotContain("Refrielectric S.A.").And.NotContain("Ibertec GmbH").And.NotContain("Planta Barakaldo");
    }

    [Fact]
    public void Los_centros_salen_de_ObtenerCentros_filtrada_por_el_cliente_del_peor_estado_al_mejor()
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador);

        Renderizar(id);

        var consulta = mediador.Enviadas.OfType<ObtenerCentrosQuery>().Single();
        consulta.ClienteId.Should().Be(id);
        consulta.OrdenarPor.Should().Be(nameof(CentroListaDto.Estado));
        consulta.Descendente.Should().BeTrue("EstadoCentro va de mejor a peor: descendente pone Bloqueado primero");
        consulta.Pagina.Should().Be(1);
        consulta.TamanoPagina.Should().Be(MaximoCentros);
        consulta.Busqueda.Should().BeNull();
        consulta.Estado.Should().BeNull();
    }

    [Fact]
    public void El_anillo_cuenta_centros_sin_incidencias_y_excluye_Sin_gestion_CAE()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.AddRange([Centro("Vigente", EstadoCentro.Vigente),
            Centro("Por vencer", EstadoCentro.Urgente, proximas: 1), Centro("Sin CAE", EstadoCentro.SinGestionCae)]);
        mediador.TotalCentros = 3;
        Registrar(mediador);
        var cut = Renderizar(id);

        cut.Find("[data-pieza=anillo]").GetAttribute("aria-label").Should().Be("1 de 2 centros con gestión CAE sin incidencias");
        cut.Find(".anillo-cumplimiento-detalle").TextContent.Should().Be("1 de 2 centros");
        cut.Find(".cliente360-sin-gestion-cae").TextContent.Should().Contain("Sin gestión CAE · no cuentan en el anillo").And.Contain("Sin CAE");
        cut.FindAll(".cliente360-sin-gestion-cae .fila-relacion").Should().ContainSingle();
        var sinGestion = cut.Find(".cliente360-sin-gestion-cae");
        sinGestion.HasAttribute("aria-label").Should().BeFalse();
        sinGestion.GetAttribute("aria-labelledby").Should().Be(sinGestion.QuerySelector("h3")!.Id);
        sinGestion.QuerySelector(".lista-relaciones")!.GetAttribute("aria-label").Should().Be("Centros sin gestión CAE");
        cut.FindAll(".lista-relaciones[aria-label='Centros de este Cliente']").Should().ContainSingle();
        cut.FindAll(".fila-relacion-nombre").Select(x => x.TextContent.Trim()).Should().Equal("Vigente", "Por vencer", "Sin CAE");
    }

    [Fact]
    public async Task La_franja_cuenta_antes_de_filtrar_y_conserva_la_busqueda_en_la_URL()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.AddRange([Centro("Planta vencida", EstadoCentro.Vencido),
            Centro("Planta vigente", EstadoCentro.Vigente), Centro("Almacén", EstadoCentro.Vencido)]);
        mediador.TotalCentros = 3;
        Registrar(mediador);
        var cut = Renderizar(id, "?q=Planta");
        var consultas = mediador.Enviadas.Count;
        cut.Find(".franja-estado [data-estado=Vencido] .franja-estado-recuento").TextContent.Should().Be("1");

        await cut.Find(".franja-estado [data-estado=Vencido]").ClickAsync(new MouseEventArgs());
        cut.FindAll(".fila-relacion-nombre").Select(x => x.TextContent.Trim()).Should().Equal("Planta vencida");
        Services.GetRequiredService<NavigationManager>().Uri.Should().Contain("q=Planta").And.Contain("estado=Vencido");
        cut.Find(".franja-estado [data-estado=Vigente] .franja-estado-recuento").TextContent.Should().Be("1");
        cut.FindAll(".cliente360-resumen-lista").Should().BeEmpty("sin la línea «Mostrando N de M · del peor estado al mejor» (2026-10-18)");
        mediador.Enviadas.Should().HaveCount(consultas, "el filtro actúa sobre la lista ya cargada");
        cut.Find("[data-pieza=anillo]").GetAttribute("aria-label").Should().StartWith("1 de 3");
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void El_anillo_excluye_al_Centro_vigente_con_bloqueo_de_acceso_visible(bool bloqueado, int sinIncidencias)
    {
        var (id, mediador) = ClienteBase();
        var centro = Centro("Centro documentalmente vigente", EstadoCentro.Vigente, cumplimiento: 100);
        mediador.Centros.Add(centro);
        if (bloqueado)
            mediador.Bloqueos.Add(Bloqueo(id, centro.Nombre, Guid.NewGuid(), "Ana Alba") with { CentroId = centro.Id });
        Registrar(mediador);
        var cut = Renderizar(id);
        cut.Find("[data-pieza=anillo]").GetAttribute("aria-label").Should().Be($"{sinIncidencias} de 1 centro con gestión CAE sin incidencias");
        cut.Find(".anillo-cumplimiento-detalle").TextContent.Should().Be($"{sinIncidencias} de 1 centro");
    }

    [Theory]
    [InlineData("es", "centro")]
    [InlineData("ca-ES", "centre")]
    public void El_anillo_de_un_solo_Centro_usa_el_singular_en_es_y_ca(string idioma, string singular)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(idioma);
            var (id, mediador) = ClienteBase();
            mediador.Centros.Add(Centro("Centro", EstadoCentro.Vigente));
            Registrar(mediador);
            var cut = Renderizar(id);
            cut.Find(".anillo-cumplimiento-detalle").TextContent.Should().Be($"1 de 1 {singular}");
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public void Si_fallan_varios_recuentos_de_la_ficha_se_avisa_una_sola_vez()
    {
        var (id, mediador) = ClienteBase();
        mediador.FallanLosRecuentos = true;
        Registrar(mediador);
        var toasts = Services.GetRequiredService<ToastService>();

        Renderizar(id);

        toasts.Mensajes.Where(m => m.Tono == TonoToast.Error).Should().ContainSingle(
            "documentación y agenda fallan a la vez y el aviso es el mismo: uno por ficha, no uno por consulta");
    }

    [Fact]
    public void Sin_lectura_de_bloqueos_no_se_presenta_un_anillo_favorable()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.Add(Centro("Planta", EstadoCentro.Vigente));
        mediador.TotalCentros = 1;
        mediador.FallaLecturaBloqueos = true;
        Registrar(mediador);
        var cut = Renderizar(id);

        cut.FindAll("[data-pieza=anillo]").Should().BeEmpty("no se ha medido la ausencia de bloqueos");
        cut.FindAll(".fila-relacion-nombre").Should().ContainSingle();
    }

    [Fact]
    public void El_estado_en_el_enlace_filtra_la_lista_y_marca_su_contador()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.AddRange([Centro("Vencida", EstadoCentro.Vencido), Centro("Vigente", EstadoCentro.Vigente)]);
        mediador.TotalCentros = 2;
        Registrar(mediador);
        var cut = Renderizar(id, "?estado=Vencido");

        cut.FindAll(".fila-relacion-nombre").Select(x => x.TextContent.Trim()).Should().Equal("Vencida");
        cut.Find(".franja-estado [data-estado=Vencido]").GetAttribute("aria-pressed").Should().Be("true");
    }

    [Fact]
    public void El_motivo_separa_pendientes_de_vencidos_y_cuenta_trabajadores_bloqueados_sin_duplicarlos()
    {
        var (id, mediador) = ClienteBase();
        var centro = Centro("Planta", EstadoCentro.Faltante) with
        {
            Recuentos = new RecuentosCentroDto([Incidencia(EstadoDocumento.Faltante), Incidencia(EstadoDocumento.Vencido)], [])
        };
        mediador.Centros.Add(centro);
        mediador.TotalCentros = 1;
        var trabajadorId = Guid.NewGuid();
        var bloqueo = Bloqueo(id, centro.Nombre, trabajadorId, "Ana Alba") with { CentroId = centro.Id };
        mediador.Bloqueos.AddRange([bloqueo, bloqueo with { TipoDocumentoId = Guid.NewGuid() }]);
        Registrar(mediador);
        var cut = Renderizar(id);

        cut.Find(".fila-relacion-detalle").TextContent.Should().Contain("1 vencido").And.Contain("1 pendiente")
            .And.NotContain("2 vencidos");
        // Tercer motivo: va en el «+1» hacia el Centro 360 (2026-11-08), sin duplicar al Trabajador.
        cut.Find(".fila-relacion-detalle a.avisos-recortados-mas").GetAttribute("aria-label").Should()
            .StartWith("+1: 1 trabajador bloqueado.");
        cut.Find("[data-pieza=anillo]").GetAttribute("aria-label").Should().StartWith("0 de 1");
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void Empresas_solo_se_ofrece_si_no_hay_una_unica_Empresa_contratista(int cantidad, bool visible)
    {
        var (id, mediador) = ClienteBase();
        mediador.Empresas.AddRange(Enumerable.Range(0, cantidad).Select(i => new EmpresaDeClienteDto(Guid.NewGuid(), $"Contratista {i}", null)));
        Registrar(mediador);
        var cut = Renderizar(id, "?pestana=empresas&q=vigo&extra=conservar");
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerSubcontratasDeClienteQuery>().Should().ContainSingle());
        cut.FindAll("[role=tab]").Any(t => t.TextContent.StartsWith("Empresas", StringComparison.Ordinal)).Should().Be(visible);
        cut.Find(".pestanas-boton-activa").TextContent.Should().StartWith(visible ? "Empresas" : "Centros");
        if (visible)
            Textos(cut.FindAll("[role=tab]")).Should().Equal([
                "Centros0 centros", "Empresas2 empresas", "Subcontratas0 subcontratas", "Documentación", "Agenda", "Ficha", "Historial"]);
        cut.Find(".cabecera-identidad-datos").TextContent.Should().NotContain("Contratista:");
        new Uri(Services.GetRequiredService<NavigationManager>().Uri).Query.Should().Contain("q=vigo").And.Contain("extra=conservar");
    }

    [Fact]
    public void Pasar_de_una_a_varias_Empresas_contratistas_restituye_la_pestana_sin_recrear_la_ficha()
    {
        var (id, mediador) = ClienteBase();
        mediador.EmpresasPorCliente[id] = [new(Guid.NewGuid(), "Única contratista", null)];
        var otro = Guid.NewGuid();
        mediador.Detalles[otro] = mediador.Detalles[id] with { Id = otro, RazonSocial = "Cliente B" };
        mediador.EmpresasPorCliente[otro] = [new(Guid.NewGuid(), "Primera contratista B", null), new(Guid.NewGuid(), "Segunda contratista B", null)];
        Registrar(mediador);
        var cut = Renderizar(id, "?pestana=empresas");
        cut.Find(".pestanas-boton-activa").TextContent.Should().StartWith("Centros");
        Services.GetRequiredService<NavigationManager>().NavigateTo($"clientes/{otro}?pestana=empresas");
        cut.Render(p => p.Add(x => x.ClienteId, otro));
        cut.WaitForAssertion(() => cut.Find(".pestanas-boton-activa").TextContent.Should().StartWith("Empresas"));
        cut.FindAll(".fila-relacion-nombre").Select(f => f.TextContent).Should().Equal("Primera contratista B", "Segunda contratista B");
    }

    // ── Pestañas ──────────────────────────────────────────────────────────

    [Fact]
    public void Las_pestanas_van_en_el_orden_del_mockup_con_recuentos_y_Centros_por_defecto()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.AddRange([Centro("Planta Barakaldo", EstadoCentro.Vigente), Centro("Almacén Getafe", EstadoCentro.Vigente)]);
        mediador.TotalCentros = 2;
        mediador.Empresas.Add(new EmpresaDeClienteDto(Guid.NewGuid(), "Ibertec GmbH", null));
        Registrar(mediador);

        var cut = Renderizar(id);

        Textos(cut.FindAll("[role=tab]")).Should().Equal([
            "Centros2 centros", "Subcontratas0 subcontratas", "Documentación",
            "Agenda", "Ficha", "Historial"]);
        cut.FindAll("[role=tab]").Should().HaveCount(6);
        cut.FindAll("[role=tab]").Select(t => t.TextContent).Should().NotContain(t => t.Contains("Blindaje"));
        cut.Find(".pestanas-boton-activa").TextContent.Should().StartWith("Centros");
    }

    [Theory]
    [InlineData("agenda", "Agenda")]
    [InlineData("historial", "Historial")]
    public void Agenda_e_Historial_se_abren_por_URL_con_la_entidad_original(string pestana, string titulo)
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador);
        ComponentFactories.AddStub<PestanaAgendaContactos>();
        ComponentFactories.AddStub<PestanaHistorial>();

        var cut = Renderizar(id, $"?pestana={pestana}");

        cut.Find("[role=tab][aria-selected=true]").TextContent.Trim().Should().Be(titulo);
        if (pestana == "agenda")
        {
            var parametros = cut.FindComponent<Stub<PestanaAgendaContactos>>().Instance.Parameters;
            parametros.Get(p => p.PropietarioId).Should().Be(id);
            parametros.Get(p => p.Tipo).Should().Be(TipoPropietarioAgenda.Cliente);
        }
        else
        {
            var parametros = cut.FindComponent<Stub<PestanaHistorial>>().Instance.Parameters;
            parametros.Get(p => p.EntidadId).Should().Be(id);
            parametros.Get(p => p.EntidadTipo).Should().Be("Cliente");
        }
    }

    [Fact]
    public void La_certificacion_no_se_precarga_desde_Centros()
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador);

        Renderizar(id);

        mediador.Enviadas.OfType<ObtenerBlindajeEmpresasDeClienteQuery>().Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerHistorialCertificacionesTgssQuery>().Should().BeEmpty();
    }

    /// <summary>Maqueta del 20-10: «Agenda» lleva la cifra de sus contactos.</summary>
    [Fact]
    public void La_pestana_Agenda_lleva_la_cifra_de_sus_contactos()
    {
        var (id, mediador) = ClienteBase();
        mediador.Contactos.AddRange(Enumerable.Range(0, 3).Select(i => new ContactoAgendaDto(
            Guid.NewGuid(), $"Contacto {i}", $"c{i}@ejemplo.test", null, null, null, i == 0, false, false, [], [], [])));
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.WaitForAssertion(() => Textos(cut.FindAll("[role=tab]")).Should().Contain("Agenda3 contactos"));
    }

    [Fact]
    public void La_pestana_Agenda_sin_contactos_no_enseña_cero()
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerAgendaContactosQuery>().Should().ContainSingle());
        Textos(cut.FindAll("[role=tab]")).Should().Contain("Agenda");
    }

    [Fact]
    public void La_pestana_activa_se_lee_de_la_URL_y_se_escribe_en_ella()
    {
        var (id, mediador) = ClienteBase();
        mediador.Subcontratas.Add(new SubcontrataDeClienteDto(Guid.NewGuid(), "Andamios Cantábrico S.L."));
        Registrar(mediador);
        var cut = Renderizar(id, "?pestana=subcontratas");
        cut.Find(".pestanas-boton-activa").TextContent.Should().StartWith("Subcontratas");

        cut.FindAll("[role=tab]").Single(t => t.TextContent.StartsWith("Empresas")).Click();

        cut.WaitForAssertion(() => cut.Find(".pestanas-boton-activa").TextContent.Should().StartWith("Empresas"));
        new Uri(Services.GetRequiredService<NavigationManager>().Uri).Query.Should().Be("?pestana=empresas");
    }

    [Fact]
    public void Una_pestana_desconocida_en_la_URL_cae_en_Centros()
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador);

        var cut = Renderizar(id, "?pestana=inventada");

        cut.Find(".pestanas-boton-activa").TextContent.Should().StartWith("Centros");
    }

    // ── Filas ─────────────────────────────────────────────────────────────

    // Decisión del 2026-10-09: los Centros son del Cliente de la ficha, que es su titular. «Empresa: X» bajo el Centro se
    // leía como si la Empresa fuera la dueña.
    [Fact]
    public void Con_una_sola_Empresa_contratista_la_fila_del_centro_tambien_nombra_la_Empresa()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.AddRange([
            Centro("Planta Barakaldo", EstadoCentro.Bloqueado, vencidas: 3, empresa: "Montajes Ebro S.L."),
            Centro("Oficinas Bilbao", EstadoCentro.Vigente, empresa: "Montajes Ebro S.L.")]);
        mediador.Empresas.Add(new EmpresaDeClienteDto(Guid.NewGuid(), "Montajes Ebro S.L.", null));
        Registrar(mediador);

        var cut = Renderizar(id);

        // La consulta barata siguiente fija que terminó la carga de Empresas; la pestaña redundante ya no se dibuja.
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerSubcontratasDeClienteQuery>().Should().ContainSingle());
        cut.FindAll(".pestanas-boton").Select(b => b.TextContent).Should().NotContain(t => t.StartsWith("Empresas"));
        var filas = cut.FindAll("li.fila-relacion");
        filas[0].QuerySelector(".fila-relacion-detalle")!.TextContent.Should().Be("Empresas: Montajes Ebro S.L.3 vencidos");
        filas[1].QuerySelector(".fila-relacion-detalle")!.TextContent.Should().Be("Empresas: Montajes Ebro S.L.Todo validado en la plataforma");
        cut.FindAll("li.fila-relacion").Should().OnlyContain(f => f.TextContent.Contains("Empresas: Montajes Ebro S.L."));
    }

    /// <summary>
    /// Petición de Chris del 2026-11-08: una fila de Centro no acumula avisos. Muestra dos recuentos y el resto va en
    /// «+N», que enlaza al Centro 360 y nombra lo que esconde.
    /// </summary>
    [Fact]
    public void Con_mas_de_dos_motivos_la_fila_muestra_dos_y_un_mas_N_al_Centro_360()
    {
        var (id, mediador) = ClienteBase();
        var barakaldo = Centro("Planta Barakaldo", EstadoCentro.Vencido, vencidas: 3, proximas: 2, empresa: "Montajes Ebro S.L.");
        mediador.Centros.Add(barakaldo);
        mediador.Bloqueos.Add(Bloqueo(id, "Planta Barakaldo", Guid.NewGuid(), "Juan Pérez") with { CentroId = barakaldo.Id });
        Registrar(mediador);

        var cut = Renderizar(id);

        var avisos = cut.Find("li.fila-relacion [data-pieza='avisos-recortados']");
        avisos.TextContent.Should().StartWith("3 vencidos · 1 trabajador bloqueado").And.NotContain("por vencer");
        var mas = avisos.QuerySelector("a.avisos-recortados-mas")!;
        mas.TextContent.Should().Be("+1");
        mas.GetAttribute("href").Should().Be($"/centros/{barakaldo.Id}");
        mas.GetAttribute("aria-label").Should().Contain("2 por vencer").And.Contain("Planta Barakaldo");
    }

    [Fact]
    public void Con_varias_Empresas_contratistas_las_filas_rotulan_Empresas()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.AddRange([
            Centro("Planta Barakaldo", EstadoCentro.Bloqueado, vencidas: 3, proximas: 1, empresa: "Montajes Ebro S.L."),
            Centro("Oficinas Bilbao", EstadoCentro.Vigente)]);
        mediador.Empresas.AddRange([
            new EmpresaDeClienteDto(Guid.NewGuid(), "Ibertec GmbH", null),
            new EmpresaDeClienteDto(Guid.NewGuid(), "Montajes Ebro S.L.", null)]);
        Registrar(mediador);

        var cut = Renderizar(id);

        // Maqueta 17-10: una línea por cosa bajo el nombre (contratista; motivos).
        cut.WaitForAssertion(() => Textos(cut.FindAll("li.fila-relacion .cliente360-linea-detalle")).Should().Equal([
            "Empresas: Montajes Ebro S.L.", "3 vencidos · 1 por vencer",
            "Empresas: Ibertec GmbH", "Todo validado en la plataforma"]));
        cut.FindAll("li.fila-relacion").Select(f => f.TextContent).Should().NotContain(t => t.Contains("Empresa:"));
    }

    [Fact]
    public void Al_cambiar_de_Cliente_empresarial_las_filas_actualizan_sus_Empresas()
    {
        var (idA, mediador) = ClienteBase();
        mediador.CentrosPorCliente[idA] = [Centro("Planta Barakaldo", EstadoCentro.Vigente, empresa: "Montajes Ebro S.L.")];
        mediador.EmpresasPorCliente[idA] = [
            new EmpresaDeClienteDto(Guid.NewGuid(), "Ibertec GmbH", null),
            new EmpresaDeClienteDto(Guid.NewGuid(), "Montajes Ebro S.L.", null)];
        var idB = Guid.NewGuid();
        mediador.Detalles[idB] = new ClienteDetalleDto(idB, "Aislamientos Nervión S.L.", "B-99.000.111", false, null, Alta, null, Guid.NewGuid());
        mediador.Resumenes[idB] = new ResumenClienteDto(idB, "Aislamientos Nervión S.L.", "B-99.000.111", false, Alta, null, 1, 7);
        mediador.CentrosPorCliente[idB] = [Centro("Nave logística Tudela", EstadoCentro.Vigente, empresa: "Montajes Ebro S.L.")];
        mediador.EmpresasPorCliente[idB] = [new EmpresaDeClienteDto(Guid.NewGuid(), "Montajes Ebro S.L.", null)];
        Registrar(mediador);
        var cut = Renderizar(idA);
        cut.WaitForAssertion(() => cut.Find("li.fila-relacion .fila-relacion-detalle").TextContent
            .Should().Be("Empresas: Montajes Ebro S.L.Todo validado en la plataforma"));

        Services.GetRequiredService<NavigationManager>().NavigateTo($"clientes/{idB}");
        cut.Render(p => p.Add(x => x.ClienteId, idB));

        cut.WaitForAssertion(() => cut.Find("li.fila-relacion .fila-relacion-nombre").TextContent.Should().Contain("Nave logística Tudela"));
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerEmpresasDeClienteQuery>().Should().Contain(new ObtenerEmpresasDeClienteQuery(idB)));
        cut.Find("li.fila-relacion .fila-relacion-detalle").TextContent.Should().Be("Empresas: Montajes Ebro S.L.Todo validado en la plataforma");
        cut.FindAll("li.fila-relacion").Select(f => f.TextContent)
            .Should().Contain(t => t.Contains("Empresas: Montajes Ebro S.L."));
        cut.Find(".cabecera-identidad-datos").TextContent.Should().NotContain("Contratista:");
    }

    // Medidas de pastilla de la maqueta 17-10: «Crítico» va en la normal; la pastilla de estado de la cabecera y la
    // de cada fila de Centro, en la pequeña (.badge-pequeno).
    [Fact]
    public void Las_pastillas_de_estado_son_pequenas_y_el_resto_de_la_ficha_usa_la_normal()
    {
        var (id, mediador) = ClienteBase(critico: true);
        mediador.Centros.AddRange([
            Centro("Planta Barakaldo", EstadoCentro.Bloqueado, vencidas: 2),
            Centro("Almacén Getafe", EstadoCentro.Vencido, vencidas: 1, proximas: 1)]);
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.FindAll(".badge").Should().HaveCountGreaterThan(3, "Crítico, el peor estado y dos estados de Centro");
        cut.FindAll(".cabecera-identidad-titular .badge-pequeno").Should().BeEmpty();
        cut.FindAll("li.fila-relacion .badge").Should().OnlyContain(b => b.ClassList.Contains("badge-pequeno"));
        cut.Find("[data-peor-estado]").ClassList.Should().Contain("badge-pequeno");
    }

    // ── Cabecera: peor estado, acción principal y menú (maqueta 17-10) ────

    [Fact]
    public void La_cabecera_termina_en_la_pastilla_del_peor_estado_de_los_Centros_con_gestion_CAE()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.AddRange([
            Centro("Vigente", EstadoCentro.Vigente), Centro("Planta Barakaldo", EstadoCentro.Vencido, vencidas: 1),
            Centro("Sin CAE", EstadoCentro.SinGestionCae)]);
        mediador.TotalCentros = 3;
        Registrar(mediador);

        var cut = Renderizar(id);

        var peor = cut.Find(".cabecera-identidad-datos [data-peor-estado]");
        peor.TextContent.Trim().Should().Be(Features.Centros.EstadoCentroUi.Texto(EstadoCentro.Vencido, null));
        peor.ClassList.Should().Contain("badge-peligro");
    }

    // El peor estado sale de la gravedad (CalculadoraEstadoCentro.Gravedad), no del valor numérico del enum, congelado por la API v1:
    // por número Pendiente (7) ganaría a Bloqueado (5) y Faltante (4) a Vencido (3), al revés que en la lista ordenada por gravedad.
    [Theory]
    [InlineData(EstadoCentro.Bloqueado, EstadoCentro.Pendiente, EstadoCentro.Bloqueado)]
    [InlineData(EstadoCentro.Pendiente, EstadoCentro.Bloqueado, EstadoCentro.Bloqueado)]
    [InlineData(EstadoCentro.Vencido, EstadoCentro.Faltante, EstadoCentro.Vencido)]
    [InlineData(EstadoCentro.Faltante, EstadoCentro.Vencido, EstadoCentro.Vencido)]
    public void El_peor_estado_de_la_cabecera_se_decide_por_gravedad_y_no_por_el_numero_del_enum(
        EstadoCentro primero, EstadoCentro segundo, EstadoCentro esperado)
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.AddRange([Centro("Primero", primero), Centro("Segundo", segundo)]);
        mediador.TotalCentros = 2;
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.Find(".cabecera-identidad-datos [data-peor-estado]").TextContent.Trim()
            .Should().Be(Features.Centros.EstadoCentroUi.Texto(esperado, null));
    }

    [Fact]
    public void El_Usuario_de_Cliente_ve_la_Ficha_con_el_resumen_y_sin_Editar()
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador, Roles.Cliente);

        var cut = Renderizar(id, "?pestana=ficha");

        var tarjeta = cut.Find(".cliente360-ficha");
        tarjeta.QuerySelector(".tarjeta-titulo")!.TextContent.Should().Be("Tolerancia de documentos");
        cut.WaitForAssertion(() => cut.Find("[data-tolerancia-resumen]").TextContent.Should().Be("Ningún tipo con tolerancia"));
        tarjeta.QuerySelectorAll("button").Should().BeEmpty("sin escritura no hay «Editar →»");
    }

    [Fact]
    public void Cambiar_a_Ficha_por_la_URL_en_el_mismo_Cliente_lee_el_resumen_de_tolerancias()
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador);
        var cut = Renderizar(id);
        mediador.Enviadas.OfType<ObtenerToleranciasClienteEmpresarialQuery>().Should().BeEmpty("solo la Ficha las necesita");

        Services.GetRequiredService<NavigationManager>().NavigateTo($"clientes/{id}?pestana=ficha");
        cut.Render(p => p.Add(x => x.ClienteId, id));

        cut.WaitForAssertion(() => cut.Find("[data-tolerancia-resumen]").TextContent.Should().Be("Ningún tipo con tolerancia"));
        mediador.Enviadas.OfType<ObtenerToleranciasClienteEmpresarialQuery>().Should().ContainSingle();
    }

    [Fact]
    public void Sin_Centros_con_gestion_CAE_la_cabecera_no_afirma_un_peor_estado()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.Add(Centro("Sin CAE", EstadoCentro.SinGestionCae));
        mediador.TotalCentros = 1;
        Registrar(mediador);
        Renderizar(id).FindAll("[data-peor-estado]").Should().BeEmpty("sin gestión CAE no hay estado documental que resumir");
    }

    [Fact]
    public void Con_la_lista_truncada_la_cabecera_no_afirma_un_peor_estado_global()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.Add(Centro("Planta", EstadoCentro.Vencido, vencidas: 1));
        mediador.TotalCentros = 250;
        Registrar(mediador);
        Renderizar(id).FindAll("[data-peor-estado]").Should().BeEmpty("la lista truncada no define el peor estado global");
    }

    [Theory]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, false)]
    [InlineData(Roles.Cliente, false)]
    public void Editar_Cliente_es_la_accion_principal_y_el_menu_lleva_la_tolerancia_solo_con_escritura(string rol, bool puedeEscribir)
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador, rol);

        var cut = Renderizar(id);

        var acciones = cut.Find(".cabecera-identidad-acciones");
        Textos(acciones.QuerySelectorAll("button.boton-primario")).Should().Equal(puedeEscribir ? ["Editar Cliente"] : []);
        acciones.QuerySelectorAll(".menu-acciones-disparador").Should().HaveCount(puedeEscribir ? 1 : 0, "a Consulta no se le deja un menú vacío");
        if (puedeEscribir)
        {
            acciones.QuerySelector(".menu-acciones-disparador")!.Click();
            Textos(cut.FindAll("[role=menuitem]")).Should().Equal(["Tolerancia de documentos", "Dar de baja"]);
        }
    }

    // ── Pestaña Ficha: tolerancia por defecto (antes, tarjeta del lateral) ─

    [Theory]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, false)]
    public void La_pestana_Ficha_resume_la_tolerancia_y_su_Editar_solo_se_ofrece_con_escritura(string rol, bool puedeEscribir)
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador, rol);

        var cut = Renderizar(id, "?pestana=ficha");

        cut.Find("[role=tab][aria-selected=true]").TextContent.Trim().Should().Be("Ficha");
        var tarjeta = cut.Find(".cliente360-ficha");
        tarjeta.QuerySelector(".tarjeta-titulo")!.TextContent.Should().Be("Tolerancia de documentos");
        cut.WaitForAssertion(() => cut.Find("[data-tolerancia-resumen]").TextContent.Should().Be("Ningún tipo con tolerancia"));
        tarjeta.QuerySelectorAll("button").Should().HaveCount(puedeEscribir ? 1 : 0);
        if (puedeEscribir)
            tarjeta.QuerySelector("button")!.TextContent.Trim().Should().Be("Editar →");
    }

    [Fact]
    public void El_lateral_ya_no_lleva_la_tarjeta_de_tolerancia_y_Informacion_enseña_el_CIF_copiable()
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador);

        var cut = Renderizar(id);

        var lateral = cut.Find("aside");
        lateral.TextContent.Should().NotContain("Configurar tolerancias");
        // Maqueta 17-10: «Plataforma CAE» va entre «Información» y «Nota interna» (caja propia desde el 2026-10-18).
        Textos(lateral.QuerySelectorAll(".tarjeta-titulo")).Should().Equal(["Información", "Plataforma CAE", "Nota interna"]);
        lateral.TextContent.Should().Contain("Identificación fiscal").And.Contain("A-48.220.917");
    }

    [Fact]
    public void Cada_centro_enlaza_a_su_pagina_y_su_boton_360_abre_su_panel()
    {
        var (id, mediador) = ClienteBase();
        var bloqueado = Centro("Planta Barakaldo", EstadoCentro.Bloqueado, vencidas: 3, proximas: 1, cumplimiento: 40,
            empresa: "Montajes Ebro S.L.");
        var vigente = Centro("Oficinas Bilbao", EstadoCentro.Vigente, cumplimiento: null);
        mediador.Centros.AddRange([bloqueado, vigente]);
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.FindAll(".cliente360-resumen-lista").Should().BeEmpty("sin la línea «Mostrando N de M · del peor estado al mejor» (2026-10-18)");
        var filas = cut.FindAll("li.fila-relacion");
        // Maqueta 17-10: el nombre abre la consulta rápida (botón) y el icono 360 es el enlace a la página del Centro.
        filas.Select(f => f.QuerySelector("a.boton-360")!.GetAttribute("href"))
            .Should().Equal([$"/centros/{bloqueado.Id}", $"/centros/{vigente.Id}"], "el orden es el de la consulta: peor primero");
        filas.Select(f => f.QuerySelector("a.fila-relacion-enlace")!.GetAttribute("href"))
            .Should().Equal($"/centros/{bloqueado.Id}", $"/centros/{vigente.Id}");
        filas.Should().OnlyContain(f => f.QuerySelector("a.fila-relacion-nombre") == null);
        filas[0].GetAttribute("data-tono").Should().Be("peligro", "la fila con problema se tiñe, como .fila-tinte-rojo");
        filas[1].GetAttribute("data-tono").Should().BeNull();
        filas[0].QuerySelector(".fila-relacion-detalle")!.TextContent.Should().Be("Empresas: Montajes Ebro S.L.3 vencidos · 1 por vencer");
        filas[1].QuerySelector(".fila-relacion-detalle")!.TextContent.Should().Be("Empresas: Ibertec GmbHTodo validado en la plataforma");
        filas[0].QuerySelector(".cliente360-cumplimiento")!.TextContent.Trim().Should().Be("40 %");
        filas[1].QuerySelector(".cliente360-cumplimiento")!.TextContent.Trim().Should().Be("Sin requisitos");
        filas[0].QuerySelector(".badge")!.TextContent.Trim().Should().Be(Features.Centros.EstadoCentroUi.Texto(EstadoCentro.Bloqueado));

        filas[0].QuerySelector("button.fila-relacion-nombre")!.Click();

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().Be(
            new WorkspaceFrame(EntidadWorkspace.Centro, bloqueado.Id, "Planta Barakaldo", "informacion"));
    }

    [Fact]
    public void Con_mas_centros_de_los_que_se_pintan_la_lista_lo_dice()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.AddRange([Centro("Planta Barakaldo", EstadoCentro.Bloqueado), Centro("Almacén Getafe", EstadoCentro.Vencido)]);
        mediador.TotalCentros = 250;
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.FindAll("[data-pieza=anillo]").Should().BeEmpty("una lista truncada no define una fracción global");
        cut.Find("[data-recuentos-parciales]").TextContent.Should().Be("Los recuentos y filtros corresponden a los 2 Centros cargados de 250.");
        cut.FindAll(".cliente360-indicador-boton").Should().BeEmpty();
    }

    [Fact]
    public void Cada_empresa_enlaza_a_su_pagina_con_su_CIF_y_su_boton_360_abre_su_panel()
    {
        var (id, mediador) = ClienteBase();
        var empresa = new EmpresaDeClienteDto(Guid.NewGuid(), "Ibertec GmbH", "B-12345678");
        mediador.Empresas.Add(empresa);
        mediador.Empresas.Add(new EmpresaDeClienteDto(Guid.NewGuid(), "Otra contratista", null));
        Registrar(mediador);
        var cut = Renderizar(id, "?pestana=empresas");

        var fila = cut.Find("li.fila-relacion");
        fila.QuerySelector("a.boton-360")!.GetAttribute("href").Should().Be($"/empresas/{empresa.Id}");
        fila.QuerySelector("a.fila-relacion-nombre").Should().BeNull("el nombre abre la consulta rápida; el icono 360 lleva a la página");
        fila.QuerySelector(".fila-relacion-detalle")!.TextContent.Should().Be("B-12345678");

        fila.QuerySelector("button.fila-relacion-nombre")!.Click();

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().Be(
            new WorkspaceFrame(EntidadWorkspace.Empresa, empresa.Id, "Ibertec GmbH", "informacion"));
    }

    [Fact]
    public void El_nombre_de_una_subcontrata_abre_el_panel_y_el_boton_360_enlaza_a_su_pagina()
    {
        var (id, mediador) = ClienteBase();
        var subcontrata = new SubcontrataDeClienteDto(Guid.NewGuid(), "Andamios Cantábrico S.L.");
        mediador.Subcontratas.Add(subcontrata);
        Registrar(mediador);
        var cut = Renderizar(id, "?pestana=subcontratas");

        cut.Find("li.fila-relacion a.boton-360").GetAttribute("href").Should().Be($"/subcontratas/{subcontrata.Id}");

        cut.Find("li.fila-relacion button.fila-relacion-nombre").Click();

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().Be(
            new WorkspaceFrame(EntidadWorkspace.Subcontrata, subcontrata.Id, "Andamios Cantábrico S.L.", "informacion"));
    }

    [Fact]
    public void Subcontratas_muestra_filas_simples_sin_lectura_documental_de_Centros()
    {
        var (id, mediador) = ClienteBase();
        mediador.Subcontratas.Add(new(Guid.NewGuid(), "Contraparte"));
        Registrar(mediador);
        var cut = Renderizar(id, "?pestana=subcontratas");

        cut.WaitForAssertion(() => cut.FindAll("li.fila-relacion").Should().ContainSingle());
        cut.FindAll(".fila-relacion-desplegar").Should().BeEmpty();
        cut.FindAll(".fila-relacion-detalle").Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerSubcontratasConCentrosDeClienteQuery>().Should().BeEmpty();
    }

    /// <summary>
    /// ObtenerClientePorIdQuery devuelve null tanto si el cliente no existe
    /// como si queda fuera del alcance (IAlcanceDatosService + RLS): la página
    /// no distingue, no filtra la existencia, y no pide nada más.
    /// </summary>
    [Fact]
    public void Un_cliente_inexistente_o_fuera_de_alcance_pinta_FichaNoEncontrada_sin_Reintentar()
    {
        ComponentFactories.AddStub<FichaNoEncontrada>();
        var mediador = Registrar(new MediatorFalso());
        var id = Guid.NewGuid();

        Services.GetRequiredService<NavigationManager>().NavigateTo($"clientes/{id}");
        var cut = Render<ClienteDetalle>(p => p.Add(x => x.ClienteId, id));
        cut.WaitForAssertion(() => cut.RutaListaDeFichaNoEncontrada().Should().Be("/clientes"));
        cut.Markup.Should().NotContain("Reintentar");
        cut.FindAll("[data-pieza=cabecera-identidad]").Should().BeEmpty();
        // Del cliente pide solo su ficha: la página no pregunta por la entidad en ningún otro sitio (§ 4.5).
        mediador.Enviadas.Should().ContainSingle().Which.Should().BeOfType<ObtenerClientePorIdQuery>();
    }

    // ── Acciones y lateral ────────────────────────────────────────────────

    [Fact]
    public async Task El_aviso_del_Cliente_empresarial_abierto_actualiza_su_cabecera_y_conserva_la_nota_en_edicion()
    {
        var (id, mediador) = ClienteBase(notas: "Nota guardada");
        Registrar(mediador);
        var cut = Renderizar(id);
        var servicio = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.FindAll("button").Last(b => b.TextContent.Trim() == "Editar →").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] textarea").InputAsync(new ChangeEventArgs { Value = "Borrador" });

        await cut.InvokeAsync(() => servicio.NotificarEntidadGuardada(EntidadWorkspace.Cliente, Guid.NewGuid()));
        mediador.Enviadas.OfType<ObtenerClientePorIdQuery>().Should().ContainSingle();

        var actualizado = mediador.Detalles[id] with { RazonSocial = "Empresa actualizada", Version = Guid.NewGuid() };
        mediador.Detalles[id] = actualizado;
        await cut.InvokeAsync(() => servicio.NotificarEntidadGuardada(EntidadWorkspace.Cliente, id));

        cut.WaitForAssertion(() => cut.Find("h1").TextContent.Should().Contain(actualizado.RazonSocial));
        mediador.Enviadas.OfType<ObtenerClientePorIdQuery>().Should().HaveCount(2);
        var modal = cut.FindComponent<CaeManager.Web.Features.Clientes.Components.ModalNotaCliente>();
        modal.Instance.Detalle.Version.Should().Be(actualizado.Version);
        modal.Instance.Visible.Should().BeTrue();
        modal.FindComponent<CaeManager.Web.Components.DesignSystem.CampoTextarea>().Instance.Valor.Should().Be("Borrador");
    }

    [Fact]
    public async Task Si_falla_la_relectura_de_fondo_la_ficha_y_la_nota_en_edicion_siguen_a_la_vista()
    {
        var (id, mediador) = ClienteBase(notas: "Nota guardada");
        Registrar(mediador);
        var cut = Renderizar(id);
        var servicio = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.FindAll("button").Last(b => b.TextContent.Trim() == "Editar →").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] textarea").InputAsync(new ChangeEventArgs { Value = "Borrador" });

        mediador.FallaDetalle = true;
        await cut.InvokeAsync(() => servicio.NotificarEntidadGuardada(EntidadWorkspace.Cliente, id));

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerClientePorIdQuery>().Should().HaveCount(2));
        cut.Find("h1").TextContent.Should().Contain("Refrielectric");
        cut.FindComponent<CaeManager.Web.Features.Clientes.Components.ModalNotaCliente>()
            .FindComponent<CaeManager.Web.Components.DesignSystem.CampoTextarea>().Instance.Valor.Should().Be("Borrador");
    }

    [Fact]
    public async Task Con_escritura_Editar_cliente_y_los_Editar_del_lateral_abren_el_panel()
    {
        var (id, mediador) = ClienteBase(notas: "Llamar antes de ir.");
        Registrar(mediador);
        var cut = Renderizar(id);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();

        cut.Find("[data-pieza=lateral] [data-pieza=nota-interna]").TextContent.Should().Contain("Nota interna");
        cut.Find(".nota-interna-texto").TextContent.Should().Be("Llamar antes de ir.");
        cut.Find(".nota-interna-pie").TextContent.Should().Be("No la ve el Cliente.");

        await cut.Find(".cabecera-identidad-acciones button.boton-primario").ClickAsync(new MouseEventArgs());
        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Cliente, id, "Refrielectric S.A.", "informacion"));

        var editar = cut.FindAll("button").Where(b => b.TextContent.Trim() == "Editar →").ToList();
        editar.Should().HaveCount(2, "Información y Nota interna");
        await editar[1].ClickAsync(new MouseEventArgs());
        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Cliente, id, "Refrielectric S.A.", "informacion"));
        cut.FindComponent<CaeManager.Web.Features.Clientes.Components.ModalNotaCliente>().Instance.Visible.Should().BeTrue();
        cut.Find("[role=dialog]").TextContent.Should().Contain("Editar nota interna").And.Contain("No la ve el Cliente.");
    }

    [Fact]
    public void Sin_escritura_no_hay_menu_ni_Editar()
    {
        var (id, mediador) = ClienteBase();
        Registrar(mediador, Roles.Consulta);

        var cut = Renderizar(id);

        cut.FindAll(".menu-acciones").Should().BeEmpty("con su único elemento oculto quedaría un «⋯» vacío");
        cut.FindAll(".cabecera-identidad-acciones button").Should().BeEmpty("«Editar Cliente» es una escritura");
        cut.FindAll("button").Where(b => b.TextContent.Trim() == "Editar →").Should().BeEmpty();
        cut.Find("[data-pieza=lateral] [data-pieza=nota-interna] [data-vacia=true]").TextContent.Should().Be("Sin nota interna.");
    }

    [Fact]
    public void Al_Usuario_de_Cliente_no_se_le_pinta_la_caja_de_la_nota_interna()
    {
        // El DTO lleva la nota a propósito y la bandera del servidor dice que no
        // se ve (el handler decide así para este rol): aquí se mide que la página
        // obedece la bandera y no pinta la caja.
        var (id, mediador) = ClienteBase(notas: "Llamar antes de ir.");
        mediador.Detalles[id] = mediador.Detalles[id] with { NotaInternaVisible = false };
        Registrar(mediador, Roles.Cliente);

        var cut = Renderizar(id);

        cut.Find("[data-pieza=cabecera-identidad]").TextContent.Should().Contain("Refrielectric S.A.", "la ficha de su Cliente sí se le pinta");
        cut.FindAll("[data-pieza=nota-interna]").Should().BeEmpty();
        cut.FindAll(".nota-interna-pie").Should().BeEmpty();
        cut.Markup.Should().NotContain("Llamar antes de ir.");
    }

    [Fact]
    public void El_rol_Consulta_del_lado_de_gestion_si_ve_la_nota_interna()
    {
        var (id, mediador) = ClienteBase(notas: "Llamar antes de ir.");
        Registrar(mediador, Roles.Consulta);

        var cut = Renderizar(id);

        cut.Find("[data-pieza=lateral] [data-pieza=nota-interna]").TextContent.Should().Contain("Nota interna");
        cut.Find(".nota-interna-texto").TextContent.Should().Be("Llamar antes de ir.");
    }

    // ── Buscador de la pestaña Centros y ?q= ──────────────────────────────

    private static List<string> NombresDeCentro(IRenderedComponent<ClienteDetalle> cut) =>
        Textos(cut.FindAll(".fila-relacion-nombre"));

    private (Guid Id, MediatorFalso Mediador) ClienteConTresCentros()
    {
        var (id, mediador) = ClienteBase();
        mediador.Centros.AddRange([
            Centro("Almacén Getafe", EstadoCentro.Faltante, vencidas: 1),
            Centro("Planta Vigo", EstadoCentro.Bloqueado, vencidas: 2),
            Centro("Almacén Vigo", EstadoCentro.Vigente)]);
        Registrar(mediador);
        return (id, mediador);
    }

    [Fact]
    public async Task El_buscador_de_Centros_filtra_por_nombre_lo_deja_en_la_URL_y_no_toca_el_contador()
    {
        var (id, _) = ClienteConTresCentros();
        var cut = Renderizar(id);

        await cut.Find("input[type=search]").InputAsync("VIGO");

        cut.WaitForAssertion(() => NombresDeCentro(cut).Should().BeEquivalentTo(["Planta Vigo", "Almacén Vigo"]));
        cut.FindAll("[role=tab]").First().TextContent.Should().Be("Centros3 centros");
        new Uri(Services.GetRequiredService<NavigationManager>().Uri).Query.Should().Be("?q=VIGO");
    }

    [Fact]
    public void Un_enlace_con_q_abre_la_lista_de_Centros_ya_buscada_junto_a_la_pestana()
    {
        var (id, _) = ClienteConTresCentros();

        var cut = Renderizar(id, "?pestana=centros&q=getafe");

        NombresDeCentro(cut).Should().Equal(["Almacén Getafe"]);
        cut.Find("input[type=search]").GetAttribute("value").Should().Be("getafe");
    }

    [Fact]
    public async Task Sin_coincidencias_Quitar_filtros_devuelve_los_Centros_y_limpia_la_URL()
    {
        var (id, _) = ClienteConTresCentros();
        var cut = Renderizar(id, "?q=no-existe");
        NombresDeCentro(cut).Should().BeEmpty();
        cut.Find(".cliente360-resumen-lista").QuerySelectorAll("button").Should().ContainSingle("con el filtro sin resultados queda «Quitar filtros»");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Quitar filtros").ClickAsync(new MouseEventArgs());

        NombresDeCentro(cut).Should().HaveCount(3);
        cut.Find("input[type=search]").GetAttribute("value").Should().BeEmpty();
        new Uri(Services.GetRequiredService<NavigationManager>().Uri).Query.Should().BeEmpty("si la URL conservara q, recargar lo repondría");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Quitar filtros");
    }

    [Fact]
    public async Task Cambiar_de_pestana_conserva_el_texto_buscado_en_la_URL()
    {
        var (id, _) = ClienteConTresCentros();
        var cut = Renderizar(id, "?q=vigo");

        await cut.FindAll("[role=tab]").Single(t => t.TextContent.StartsWith("Empresas")).ClickAsync(new MouseEventArgs());

        var consulta = new Uri(Services.GetRequiredService<NavigationManager>().Uri).Query;
        consulta.Should().Contain("pestana=empresas").And.Contain("q=vigo");
    }

    [Fact]
    public void Con_la_lista_de_Centros_cortada_el_aviso_de_recuentos_parciales_sigue_diciendo_que_no_estan_todos()
    {
        var (id, mediador) = ClienteConTresCentros();
        mediador.TotalCentros = 250;

        var cut = Renderizar(id, "?q=no-existe");

        cut.Find("[data-recuentos-parciales]").TextContent.Should().Be("Los recuentos y filtros corresponden a los 3 Centros cargados de 250.");
    }
}
