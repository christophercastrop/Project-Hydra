using Bunit;
using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Centros.Queries.ObtenerCentros;
using CaeManager.Application.Centros.Queries.ObtenerEmpresasDeCentrosVisibles;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Visitas.Queries.ObtenerProximaVisitaPorCentro;
using CaeManager.Domain.Centros;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Centros.Components;
using CaeManager.Web.Features.Centros.Pages;
using CaeManager.Web.Features.Centros.Recursos;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>
/// Lote 3 del selector de Tenant y patrón de lista en <c>/centros</c> tras el rediseño de listados
/// (fase 1): el estado 4a, la carga asíncrona de la empresa, la cabecera de una línea, la barra de
/// filtros en pastillas con chips, la agrupación por Cliente empresarial, las filas tintadas, la
/// cabecera de columnas, la fila sin menú «⋯», la vista rápida y el paginador.
/// El acordeón de asignaciones se sustituye por un stub: aquí se mide lo que pinta la PÁGINA.
/// </summary>
public partial class CentrosListaPatronTests : BunitContext
{
    public CentrosListaPatronTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura();
        ComponentFactories.AddStub<AcordeonAsignacionesCentro>();
        Services.AddLocalization();
    }

    private static readonly Guid Origen = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid EmpresaNorte = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid EmpresaSur = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");

    /// <summary>Mediador que responde por tipo, apunta lo enviado y puede retener la resolución de la empresa.</summary>
    private sealed class Mediador : IMediator
    {
        public ListaSegura<object> Enviadas { get; } = [];
        public List<CentroListaDto> Centros { get; } = [];
        public Dictionary<Guid, IReadOnlyList<VisitaResumenDto>> Visitas { get; } = [];
        public List<ClienteSelectorDto> ClientesSelector { get; } = [];
        public List<EmpresaSelectorDto> EmpresasSelector { get; } = [];

        /// <summary>Opciones del filtro «Empresa»: las Empresas de los Centros visibles (no el selector del alta).</summary>
        public List<EmpresaDeCentroDto> EmpresasDeCentros { get; } = [];

        /// <summary>Si se fija, las opciones del filtro «Empresa» esperan a esta tarea.</summary>
        public Task? RetenerEmpresasDeCentros { get; set; }

        /// <summary>Las opciones del filtro «Empresa» fallan (la consulta lanza).</summary>
        public bool FallarEmpresasDeCentros { get; set; }

        /// <summary>Por defecto, un usuario mono-Tenant: sin selector ni cabecera de empresa gestionada.</summary>
        public List<ClienteAutorizadoDto> Autorizados { get; } = [new(Guid.NewGuid(), "Propia", EsOrigen: true)];

        /// <summary>Si se fija, la respuesta de la lista de Tenants autorizados espera a esta tarea (mediador asíncrono).</summary>
        public Task? RetenerAutorizados { get; set; }

        /// <summary>El token con el que la página pidió la lista de Tenants autorizados.</summary>
        public CancellationToken? TokenDeAutorizados { get; private set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (request is ObtenerClientesAutorizadosQuery)
                TokenDeAutorizados = cancellationToken;
            if (request is ObtenerClientesAutorizadosQuery && RetenerAutorizados is { } espera)
                await espera;
            if (request is ObtenerEmpresasDeCentrosVisiblesQuery && RetenerEmpresasDeCentros is { } esperaEmpresas)
                await esperaEmpresas;
            if (request is ObtenerEmpresasDeCentrosVisiblesQuery && FallarEmpresasDeCentros)
                throw new InvalidOperationException("Fallo simulado de las opciones de Empresa.");

            return (TResponse)(request switch
            {
                ObtenerClientesAutorizadosQuery => (object)(IReadOnlyList<ClienteAutorizadoDto>)Autorizados.ToList(),
                ObtenerCentrosQuery q => Filtrar(q),
                ObtenerProximaVisitaPorCentroQuery => (IReadOnlyDictionary<Guid, IReadOnlyList<VisitaResumenDto>>)Visitas,
                ObtenerClientesParaSelectorQuery => (IReadOnlyList<ClienteSelectorDto>)ClientesSelector.ToList(),
                ObtenerEmpresasParaSelectorQuery => (IReadOnlyList<EmpresaSelectorDto>)EmpresasSelector.ToList(),
                ObtenerEmpresasDeCentrosVisiblesQuery => (IReadOnlyList<EmpresaDeCentroDto>)EmpresasDeCentros.ToList(),
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            });
        }

        /// <summary>
        /// Filtra por Cliente empresarial, por Empresa y por Centro como la consulta real (que lo prueba
        /// BusquedaYFiltrosDeListadosTests contra Postgres): si la página no enviara el filtro,
        /// se verían todos. Como ella, pagina, y el resumen por grupo —si se pide— cuenta TODAS las filas
        /// que pasan los filtros, no solo las de la página (ObtenerCentrosQueryResumenPorGrupoBajoRlsTests).
        /// </summary>
        private ResultadoPaginado<CentroListaDto> Filtrar(ObtenerCentrosQuery q)
        {
            var filas = Centros
                .Where(c => q.ClienteId is null || c.ClienteId == q.ClienteId)
                .Where(c => q.EmpresaId is null || c.EmpresaId == q.EmpresaId)
                .Where(c => q.CentroId is null || c.Id == q.CentroId)
                .ToList();
            var pagina = filas.Skip((q.Pagina - 1) * q.TamanoPagina).Take(q.TamanoPagina).ToList();
            return new ResultadoPaginado<CentroListaDto>(pagina, filas.Count, q.Pagina, q.TamanoPagina)
            {
                ResumenPorGrupo = q.ConResumenPorGrupo
                    ? filas.GroupBy(c => c.ClienteId).ToDictionary(
                        grupo => grupo.Key.ToString(),
                        grupo => new ResumenDeGrupo(
                            grupo.Count(),
                            grupo.GroupBy(c => c.Estado.ToString()).ToDictionary(porEstado => porEstado.Key, porEstado => porEstado.Count())))
                    : null
            };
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
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private static CentroListaDto Centro(string nombre, EstadoCentro estado = EstadoCentro.Vigente) => new(
        Guid.NewGuid(), nombre, "C-001", Guid.NewGuid(), "Refrielectric S.A.",
        Guid.NewGuid(), "Montajes Ebro S.L.", estado,
        CumplimientoPorcentaje: 87, RecuentosCentroDto.Vacio);

    private static readonly Guid ClienteOrion = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid ClientePegaso = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid EmpresaMontajes = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid EmpresaLimpiezas = Guid.Parse("cccccccc-0000-0000-0000-000000000002");

    /// <summary>Un Centro de un Cliente empresarial y una Empresa concretos (para agrupar y filtrar).</summary>
    private static CentroListaDto CentroDe(string nombre, Guid clienteId, Guid empresaId, EstadoCentro estado = EstadoCentro.Vigente) => new(
        Guid.NewGuid(), nombre, "C-001",
        clienteId, clienteId == ClienteOrion ? "Orion Cliente S.L." : "Pegaso Cliente S.L.",
        empresaId, empresaId == EmpresaMontajes ? "Montajes Norte S.L." : "Limpiezas Sur S.L.", estado,
        CumplimientoPorcentaje: 87, RecuentosCentroDto.Vacio);

    /// <summary>Dos Clientes empresariales: Orion con dos Centros (uno vencido, otro urgente) y Pegaso con uno al día.</summary>
    private static Mediador ConDosClientes()
    {
        var mediador = ConCentros(
            CentroDe("Almacén Vigo", ClienteOrion, EmpresaMontajes, EstadoCentro.Vencido),
            CentroDe("Planta Murcia", ClienteOrion, EmpresaMontajes, EstadoCentro.Urgente),
            CentroDe("Planta Bilbao", ClientePegaso, EmpresaLimpiezas));
        mediador.ClientesSelector.AddRange([new(ClienteOrion, "Orion Cliente S.L."), new(ClientePegaso, "Pegaso Cliente S.L.")]);
        // El filtro «Empresa» lee las Empresas de los Centros visibles; el selector del alta (alcance de
        // gestión) queda vacío, como para un usuario de portal: si la página lo usara, no habría opciones.
        mediador.EmpresasDeCentros.AddRange([new(EmpresaMontajes, "Montajes Norte S.L."), new(EmpresaLimpiezas, "Limpiezas Sur S.L.")]);
        return mediador;
    }

    /// <summary>Un Operador CAE externo con dos Tenants beneficiarios; el origen no está gestionado por Operación.</summary>
    private static Mediador ConCartera(bool origenGestionado, params CentroListaDto[] centros)
    {
        var mediador = new Mediador();
        mediador.Centros.AddRange(centros);
        mediador.Autorizados.Clear();
        mediador.Autorizados.AddRange(
        [
            new ClienteAutorizadoDto(Origen, "Operador de prueba", EsOrigen: true, EsGestionadoPorOperacion: origenGestionado),
            new ClienteAutorizadoDto(EmpresaNorte, "Empresa Norte", EsOrigen: false, EsGestionadoPorOperacion: true),
            new ClienteAutorizadoDto(EmpresaSur, "Empresa Sur", EsOrigen: false, EsGestionadoPorOperacion: true),
        ]);
        return mediador;
    }

    private static Mediador ConCentros(params CentroListaDto[] centros)
    {
        var mediador = new Mediador();
        mediador.Centros.AddRange(centros);
        return mediador;
    }

    /// <summary>Como la ve el usuario al llegar: sin agrupar (la agrupación «Por Cliente» se pide con agrupar=cliente).</summary>
    private IRenderedComponent<Centros> Renderizar(Mediador mediador, string url = "centros", Guid? tenantSeleccionado = null)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba(tenantSeleccionado));
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddScoped<IValidator<CrearCentroCommand>>(_ => new InlineValidator<CrearCentroCommand>());

        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        return Render<Centros>();
    }

    // ------------------------------------------------- lote 3 del selector: empresa gestionada activa

    /// <summary>
    /// Rediseño de listados, fase 1: la cabecera de una línea ya no repite qué empresa gestionada
    /// está activa —lo dice el selector de la barra lateral—, pero la lista sí es la de esa empresa.
    /// </summary>
    [Fact]
    public void Con_varias_empresas_gestionadas_la_lista_es_la_de_la_activa_sin_rotulo_en_la_cabecera()
    {
        var cut = Renderizar(ConCartera(origenGestionado: false, Centro("Centro Norte")), tenantSeleccionado: EmpresaSur);

        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();
        cut.Find(".cabecera-pagina .cabecera-listado-contador").TextContent.Trim().Should().Be("1");
        cut.Markup.Should().Contain("Centro Norte");
    }

    [Fact]
    public void Un_usuario_mono_Tenant_no_ve_cabecera_de_empresa_gestionada()
    {
        var cut = Renderizar(ConCentros(Centro("Centro Norte")));

        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();
        cut.FindAll(".tarjeta-fila-acordeon").Should().ContainSingle("la lista se pinta como siempre");
    }

    [Fact]
    public void Sin_empresa_elegida_y_con_el_origen_sin_gestionar_pide_elegir_y_no_muestra_datos_del_origen()
    {
        var mediador = ConCartera(origenGestionado: false, Centro("Centro del origen"));

        var cut = Renderizar(mediador);

        cut.Markup.Should().Contain("Selecciona una empresa de tu cartera");
        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty("en el estado 4a no hay empresa activa que nombrar");
        cut.FindAll(".barra-filtros-pastillas").Should().BeEmpty();
        cut.FindAll("header.cabecera-pagina .menu-acciones").Should().BeEmpty("sus descargas exportarían los datos del origen");
        cut.Markup.Should().NotContain("+ Nuevo centro").And.NotContain("Centro del origen");
        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Should().BeEmpty("no se piden los centros de la organización de origen");
    }

    [Fact]
    public async Task Retirar_la_pagina_cancela_la_resolucion_de_la_empresa_activa()
    {
        var puerta = new TaskCompletionSource();
        var mediador = ConCartera(origenGestionado: false, Centro("Centro Sur"));
        mediador.RetenerAutorizados = puerta.Task;
        var cut = Renderizar(mediador, tenantSeleccionado: EmpresaSur);

        mediador.TokenDeAutorizados.Should().NotBeNull("la resolución se pidió con el token del ciclo de vida");
        mediador.TokenDeAutorizados!.Value.IsCancellationRequested.Should().BeFalse("la página sigue montada");

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        mediador.TokenDeAutorizados!.Value.IsCancellationRequested.Should().BeTrue("al retirar la página nadie espera la respuesta");
        puerta.SetResult();
    }

    [Fact]
    public async Task Si_la_resolucion_termina_tras_retirar_la_pagina_no_se_pide_ninguna_lista()
    {
        var puerta = new TaskCompletionSource();
        var mediador = ConCartera(origenGestionado: false, Centro("Centro Sur"));
        mediador.RetenerAutorizados = puerta.Task; // este mediador ignora el token, como una dependencia mal portada
        var cut = Renderizar(mediador, tenantSeleccionado: EmpresaSur);

        await CierreDePagina.CerrarPaginaAsync(cut, this);
        puerta.SetResult();
        await Task.Delay(300); // la continuación corre en el hilo del pool: se le da margen antes de afirmar la ausencia

        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Should().BeEmpty("la página ya no existe: no hay carga posterior");
    }

    /// <summary>
    /// Patrón de listados (decisión 2026-10-08): la fila no lleva menú «⋯»; su última columna es el icono
    /// 360, un enlace real a la página del Centro con nombre accesible propio de cada fila.
    /// </summary>
    [Fact]
    public void La_fila_no_lleva_menu_y_su_ultima_columna_es_el_icono_360_con_nombre_propio()
    {
        var norte = Centro("Centro Norte");
        var sur = Centro("Centro Sur");
        var cut = Renderizar(ConCentros(norte, sur));

        cut.FindAll(".tarjeta-fila-acordeon").Should().HaveCount(2, "control positivo: las dos filas están pintadas");
        cut.FindAll(".lista-filas-acordeon .menu-acciones-disparador").Should().BeEmpty("la fila no lleva menú «⋯»");
        var iconos = cut.FindAll(".tarjeta-fila-acordeon-acciones a.boton-360-pagina");
        iconos.Select(i => i.GetAttribute("href")).Should().Equal($"/centros/{norte.Id}", $"/centros/{sur.Id}");
        iconos.Select(i => i.GetAttribute("aria-label")).Should().Equal(
            "Abrir la ficha 360 de Centro Norte", "Abrir la ficha 360 de Centro Sur");
    }

    [Fact]
    public void Con_el_origen_gestionado_y_sin_empresa_elegida_la_lista_es_la_del_origen()
    {
        var cut = Renderizar(ConCartera(origenGestionado: true, Centro("Centro del origen")));

        cut.Markup.Should().NotContain("Selecciona una empresa de tu cartera");
        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();
        cut.Markup.Should().Contain("Centro del origen");
    }

    [Fact]
    public void Mientras_se_resuelve_la_empresa_activa_no_se_monta_la_lista_ni_se_ofrece_la_exportacion()
    {
        var puerta = new TaskCompletionSource();
        var mediador = ConCartera(origenGestionado: false, Centro("Centro Sur"));
        mediador.RetenerAutorizados = puerta.Task;

        var cut = Renderizar(mediador, tenantSeleccionado: EmpresaSur);

        cut.FindAll(".barra-filtros-pastillas").Should().BeEmpty();
        cut.FindAll("header.cabecera-pagina .menu-acciones-disparador").Should().BeEmpty("el «⋯» lleva las descargas");
        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Should().BeEmpty();

        puerta.SetResult();

        cut.WaitForAssertion(() => cut.FindAll(".barra-filtros-pastillas").Should().NotBeEmpty());
        cut.FindAll("header.cabecera-pagina .menu-acciones-disparador").Should().ContainSingle("el «⋯» con las dos descargas");
        cut.Markup.Should().Contain("Centro Sur");
    }

    [Fact]
    public void Un_enlace_profundo_no_abre_el_alta_mientras_hay_que_elegir_empresa()
    {
        var mediador = ConCartera(origenGestionado: false);

        var cut = Renderizar(mediador, url: "centros?accion=crear");

        cut.Markup.Should().Contain("Selecciona una empresa de tu cartera");
        mediador.Enviadas.Select(r => r.GetType().Name).Should().OnlyContain(
            n => n == nameof(ObtenerClientesAutorizadosQuery),
            "el alta escribiría en el Tenant de origen y solo la consulta de la cartera es legítima aquí");
    }

    [Fact]
    public async Task Un_cambio_de_filtro_en_la_url_no_carga_la_lista_mientras_hay_que_elegir_empresa()
    {
        var mediador = ConCartera(origenGestionado: false, Centro("Centro del origen"));
        var cut = Renderizar(mediador);
        cut.Markup.Should().Contain("Selecciona una empresa de tu cartera", "control positivo: estamos en el 4a");

        // OnParametersSetAsync re-sincroniza desde la URL: sin la guarda, esto cargaría los centros del origen.
        await cut.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("centros?q=origen"));

        cut.Markup.Should().NotContain("Centro del origen");
        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Should().BeEmpty();
    }

    [Fact]
    public void La_lista_nunca_pide_consultas_agregadas_entre_Tenants()
    {
        // I5: «Todos» existe solo en Mi trabajo y Dashboard; una lista trabaja sobre un Tenant.
        var mediador = ConCartera(origenGestionado: false, Centro("Centro Norte"));

        var cut = Renderizar(mediador, tenantSeleccionado: EmpresaNorte);

        cut.FindAll(".tarjeta-fila-acordeon").Should().NotBeEmpty("control positivo: la lista se pintó");
        mediador.Enviadas.Select(r => r.GetType().Namespace ?? "").Should().NotContain(
            n => n.Contains(".Dashboard") || n.Contains(".MiTrabajo") || n.Contains(".Bandeja"));
    }

    // ------------------------------------------------- patrón único de lista

    /// <summary>
    /// Lista 1:1 con la maqueta: cabecera de una línea con el título y su contador, el ☑ de selección múltiple, el
    /// icono de exportación, el teclado, el «⋯» con las dos descargas y UNA primaria. Sin antetítulo ni rótulo de
    /// la empresa gestionada.
    /// </summary>
    [Fact]
    public async Task La_cabecera_es_de_una_linea_con_contador_seleccion_menu_y_una_sola_primaria()
    {
        var cut = Renderizar(ConCentros(Centro("Centro Norte"), Centro("Centro Sur")));

        var cabecera = cut.Find("header.cabecera-pagina");
        cabecera.QuerySelector(".cabecera-pagina-kicker").Should().BeNull("la maqueta no lleva antetítulo");
        cabecera.QuerySelector("h1")!.TextContent.Trim().Should().Be("Centros");
        cut.Find(".cabecera-pagina .cabecera-listado-contador").TextContent.Trim().Should().Be("2");
        var acciones = cabecera.QuerySelector(".acciones-cabecera")!;
        acciones.QuerySelectorAll("a.cabecera-listado-exportar, a.cabecera-listado-icono").Should().ContainSingle().Which.GetAttribute("aria-label").Should().Be("Exportar a Excel");
        acciones.QuerySelectorAll("button").Select(b => b.GetAttribute("aria-label") ?? b.TextContent.Trim())
            .Should().Equal("Selección múltiple", "Atajos de teclado", "Más acciones", "+ Nuevo centro");

        await cut.Find("header.cabecera-pagina .menu-acciones-disparador").ClickAsync(new MouseEventArgs());

        cut.FindAll("header.cabecera-pagina a.menu-acciones-item").Select(i => (i.TextContent.Trim(), i.GetAttribute("href")))
            .Should().SatisfyRespectively(
                todo => todo.Should().Be(("Exportar todo", "/centros/exportar.xlsx")),
                asignaciones => asignaciones.Should().Be(("Exportar asignaciones", "/asignaciones/exportar.xlsx")));
    }

    [Fact]
    public void Ninguna_accion_de_la_pagina_queda_dentro_de_la_barra_de_filtros()
    {
        var cut = Renderizar(ConCentros(Centro("Centro Norte")));

        var barra = cut.Find(".barra-filtros-pastillas");
        barra.QuerySelectorAll("a").Should().BeEmpty();
        barra.TextContent.Should().NotContain("Exportar").And.NotContain("+ Nuevo centro");
        cut.FindAll(".barra-trabajo-centros").Should().BeEmpty("la fila única de acciones ya no existe");
    }

    [Fact]
    public void El_buscador_es_Filtrar_esta_pantalla_y_promete_lo_que_busca_la_consulta()
    {
        var cut = Renderizar(ConCentros(Centro("Centro Norte")));

        var buscador = cut.Find(".barra-filtros-pastillas input[type=text]");
        buscador.GetAttribute("placeholder").Should().Be("Filtrar esta pantalla: Centro, código, Cliente o Empresa",
            "ObtenerCentrosQuery busca en los cuatro; los E2E usan este texto");
        buscador.HasAttribute("data-filtro-pantalla").Should().BeTrue("es lo que enfoca la tecla f (atajos-lista.js)");
    }

    /// <summary>
    /// El Estado ya no es una pastilla: es la franja de estado, encima de la tabla, con un botón por rótulo.
    /// Urgente y Próximo son un solo botón, «Por vencer».
    /// </summary>
    [Fact]
    public void Las_pastillas_son_Cliente_empresarial_Empresa_y_Filtros_guardados_y_el_Estado_va_en_la_franja()
    {
        var cut = Renderizar(ConDosClientes());

        cut.FindAll(".barra-filtros-pastillas .menu-acciones-disparador-pastilla").Select(p => p.GetAttribute("aria-label"))
            .Should().Equal(["Cliente", "Empresa", "Filtros guardados", "Agrupar: no"],
                "sin valor aplicado la pastilla dice solo el nombre del filtro; «Agrupar» cierra la barra, como en Trabajadores");
        cut.RotulosDeFranja().Should().Equal(
            "Todos", "Bloqueo CAE", "Vencido", "Pendiente", "Por vencer", "Vigente", "No requiere gestión CAE");
        cut.MarcadosEnFranja().Should().Equal(["Todos"], "sin filtro de estado, el marcado es «Todos»");
    }

    [Fact]
    public async Task La_busqueda_sale_como_chip_el_estado_marcado_en_la_franja_y_desmarcarlo_lo_quita_de_la_url()
    {
        var mediador = ConCentros(Centro("Centro Norte"));
        var cut = Renderizar(mediador, url: "centros?q=norte&estado=Vencido");

        var chips = cut.FindAll(".barra-filtros-pastillas .chip-filtro").Select(c => c.TextContent.Trim()).ToList();
        chips.Should().ContainSingle("el estado ya no tiene chip: se ve marcado en la franja").Which.Should().Contain("norte");
        cut.MarcadosEnFranja().Should().Equal("Vencido");
        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last().Estados.Should().Equal(EstadoCentro.Vencido);

        await cut.BotonDeFranja("Vencido").ClickAsync();

        var url = Services.GetRequiredService<NavigationManager>().Uri;
        url.Should().NotContain("estado=").And.Contain("q=norte");
        cut.MarcadosEnFranja().Should().Equal("Todos");
        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last().Estados.Should().BeNullOrEmpty();
        cut.FindAll(".barra-filtros-pastillas .chip-filtro").Should().ContainSingle();
    }

    /// <summary>
    /// «Por vencer» es un solo botón para dos estados de código: marca Urgente y Próximo a la vez, en la URL
    /// (<c>estado=Urgente,Proximo</c>) y en la consulta, y admite otro estado marcado a su lado.
    /// </summary>
    [Fact]
    public async Task Marcar_Por_vencer_en_la_franja_manda_Urgente_y_Proximo_en_la_url_y_en_la_consulta()
    {
        var mediador = ConCentros(Centro("Centro Norte"));
        var cut = Renderizar(mediador);

        await cut.BotonDeFranja("Por vencer").ClickAsync();

        var navegacion = Services.GetRequiredService<NavigationManager>();
        Uri.UnescapeDataString(navegacion.Uri).Should().EndWith("estado=Urgente,Proximo");
        var consulta = mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last();
        consulta.Estados.Should().Equal(EstadoCentro.Urgente, EstadoCentro.Proximo);
        consulta.Estado.Should().BeNull("el filtro de un solo estado ya no se usa desde la página");
        cut.MarcadosEnFranja().Should().Equal("Por vencer");

        await cut.BotonDeFranja("Vencido").ClickAsync();

        Uri.UnescapeDataString(navegacion.Uri).Should().EndWith("estado=Urgente,Proximo,Vencido");
        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last().Estados
            .Should().Equal(EstadoCentro.Urgente, EstadoCentro.Proximo, EstadoCentro.Vencido);
        cut.MarcadosEnFranja().Should().Equal("Vencido", "Por vencer");
    }

    [Fact]
    public async Task Limpiar_todo_quita_los_cuatro_filtros_de_la_url_en_una_sola_navegacion()
    {
        var url = $"centros?q=norte&estado=Vencido&cliente={ClienteOrion}&empresa={EmpresaMontajes}";
        var cut = Renderizar(ConDosClientes(), url: url);
        cut.FindAll(".barra-filtros-pastillas .chip-filtro").Should().HaveCount(3, "control positivo: búsqueda, Cliente y empresa llegaron de la URL");
        cut.MarcadosEnFranja().Should().Equal(["Vencido"], "control positivo: el cuarto filtro, el estado, llegó de la URL y está marcado en la franja");
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var navegaciones = 0;
        navegacion.LocationChanged += (_, _) => navegaciones++;

        await cut.Find(".limpiar-filtros-barra").ClickAsync();

        navegacion.Uri.Should().NotContain("q=").And.NotContain("estado=").And.NotContain("cliente=").And.NotContain("empresa=");
        navegaciones.Should().Be(1);
        cut.FindAll(".barra-filtros-pastillas .chip-filtro").Should().BeEmpty();
        cut.MarcadosEnFranja().Should().Equal("Todos");
    }

    /// <summary>
    /// El estado no tiene chip, pero sigue siendo un filtro: con solo el estado marcado, «Limpiar todo» aparece
    /// y lo quita. Si el estado dejara de contar como filtro activo, la franja sería el único modo de deshacerlo.
    /// </summary>
    [Fact]
    public async Task Con_solo_el_estado_marcado_Limpiar_todo_aparece_y_lo_quita()
    {
        var cut = Renderizar(ConCentros(Centro("Centro Norte")), url: "centros?estado=Vencido");
        cut.FindAll(".barra-filtros-pastillas .chip-filtro").Should().BeEmpty("control: el estado no pinta chip");

        await cut.Find(".limpiar-filtros-barra").ClickAsync();

        Services.GetRequiredService<NavigationManager>().Uri.Should().NotContain("estado=");
        cut.MarcadosEnFranja().Should().Equal("Todos");
    }

    /// <summary>
    /// La pastilla «Cliente empresarial» viaja en la consulta y en la URL como «cliente» —no como el
    /// «clienteId» del alta encadenada—, y su chip dice cuál.
    /// </summary>
    [Fact]
    public async Task La_pastilla_Cliente_empresarial_filtra_la_consulta_y_la_url()
    {
        var mediador = ConDosClientes();
        var cut = Renderizar(mediador);

        await Disparador(cut, "Cliente").ClickAsync();
        await cut.FindAll(".barra-filtros-pastillas [role=menuitemradio]").Single(i => i.TextContent.Trim() == "Pegaso Cliente S.L.").ClickAsync();

        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last().ClienteId.Should().Be(ClientePegaso);
        Services.GetRequiredService<NavigationManager>().Uri.Should().Contain($"cliente={ClientePegaso}").And.NotContain("clienteId=");
        cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Select(b => b.TextContent.Trim()).Should().Equal("Planta Bilbao");
        cut.FindAll(".chip-filtro").Select(c => c.TextContent.Trim()).Should().Equal("Cliente: Pegaso Cliente S.L.");
    }

    /// <summary>«Empresa» tiene pastilla propia; al aplicarla se marca activa y dice el valor.</summary>
    [Fact]
    public async Task La_pastilla_Empresa_filtra_la_consulta_y_la_url()
    {
        var mediador = ConDosClientes();
        var cut = Renderizar(mediador);
        Disparador(cut, "Empresa").ClassList.Should().NotContain("menu-acciones-disparador-activa");

        await Disparador(cut, "Empresa").ClickAsync();
        await cut.FindAll(".barra-filtros-pastillas [role=menuitemradio]").Single(i => i.TextContent.Trim() == "Montajes Norte S.L.").ClickAsync();

        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last().EmpresaId.Should().Be(EmpresaMontajes);
        Services.GetRequiredService<NavigationManager>().Uri.Should().Contain($"empresa={EmpresaMontajes}");
        cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Select(b => b.TextContent.Trim()).Should().Equal("Almacén Vigo", "Planta Murcia");
        Disparador(cut, "Empresa: Montajes Norte S.L.").ClassList.Should().Contain("menu-acciones-disparador-activa");
        cut.FindAll(".chip-filtro").Select(c => c.TextContent.Trim()).Should().Equal("Empresa: Montajes Norte S.L.");
    }

    [Theory]
    [InlineData("centros?empresa=no-es-un-guid", false)]
    [InlineData("centros?empresa=cccccccc-0000-0000-0000-000000000002", true)]
    public void Un_Id_de_empresa_de_la_url_solo_filtra_si_es_un_Id(string url, bool filtra)
    {
        var mediador = ConDosClientes();

        Renderizar(mediador, url: url);

        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last().EmpresaId.Should().Be(filtra ? EmpresaLimpiezas : null);
    }

    private static AngleSharp.Dom.IElement Disparador(IRenderedComponent<Centros> cut, string etiqueta) =>
        cut.FindAll(".barra-filtros-pastillas .menu-acciones-disparador-pastilla").Single(p => p.GetAttribute("aria-label") is { } nombre && (nombre == etiqueta || nombre.StartsWith(etiqueta + ": ", StringComparison.Ordinal)));

    /// <summary>
    /// El campo de la agrupación se rotula con el texto de su pastilla de filtro (hoy «Cliente empresarial»; el
    /// rótulo de pantalla se decide fuera de este incremento): los tests lo leen del mismo recurso que la página,
    /// para medir que el desplegable dice ese campo y no una cadena concreta.
    /// </summary>
    private string CampoCliente => Services.GetRequiredService<IStringLocalizer<TextosCentros>>()["FiltroClienteEmpresarial"].Value;

    /// <summary>La pastilla «Agrupar» de la barra: «Agrupar: no» sin agrupar y «Agrupar: por cliente» agrupada.</summary>
    private static AngleSharp.Dom.IElement DesplegableAgrupar(IRenderedComponent<Centros> cut, string etiqueta = "Agrupar") => Disparador(cut, etiqueta);

    private const string AgruparPorClienteUrl = "centros?agrupar=cliente";

    /// <summary>Los grupos «Por Cliente» nacen cerrados (como en la maqueta): abre todos los que sigan cerrados.</summary>
    private static async Task AbrirGruposAsync(IRenderedComponent<Centros> cut)
    {
        // Cada clic repinta: se vuelve a buscar el siguiente cerrado en vez de reutilizar elementos viejos.
        while (cut.FindAll("button.cabecera-grupo-centros[aria-expanded=false]") is { Count: > 0 } cerrados)
            await cerrados[0].ClickAsync();
    }

    private static async Task ElegirAgrupacionAsync(IRenderedComponent<Centros> cut, string opcion)
    {
        await DesplegableAgrupar(cut).ClickAsync();
        await cut.FindAll("[role=menuitemradio]").Single(i => i.TextContent.Trim() == opcion).ClickAsync();
    }

    /// <summary>
    /// Las opciones de «Empresa» salen de las Empresas de los Centros visibles, no del selector del alta
    /// (alcance de gestión), que para un usuario de portal va vacío aunque vea Centros con su Empresa.
    /// </summary>
    [Fact]
    public async Task Las_opciones_de_Empresa_salen_de_los_Centros_visibles_y_no_del_selector_de_gestion()
    {
        var mediador = ConDosClientes();
        mediador.EmpresasSelector.Should().BeEmpty("control: el selector de gestión no ofrece nada");
        var cut = Renderizar(mediador);

        await Disparador(cut, "Empresa").ClickAsync();

        cut.FindAll(".barra-filtros-pastillas [role=menuitemradio]").Select(i => i.TextContent.Trim())
            .Should().Equal("Todas", "Montajes Norte S.L.", "Limpiezas Sur S.L.");
        mediador.Enviadas.OfType<ObtenerEmpresasParaSelectorQuery>().Should().BeEmpty("el filtro no usa el alcance de gestión");
    }

    /// <summary>Si las opciones de «Empresa» fallan, la pastilla «Cliente empresarial» sigue ofreciendo las suyas.</summary>
    [Fact]
    public async Task Un_fallo_en_las_opciones_de_Empresa_no_vacia_las_de_Cliente_empresarial()
    {
        var mediador = ConDosClientes();
        mediador.FallarEmpresasDeCentros = true;
        var cut = Renderizar(mediador);

        await Disparador(cut, "Cliente").ClickAsync();

        cut.FindAll(".barra-filtros-pastillas [role=menuitemradio]").Select(i => i.TextContent.Trim())
            .Should().Contain("Orion Cliente S.L.").And.Contain("Pegaso Cliente S.L.");
        cut.FindAll(".tarjeta-fila-acordeon").Should().HaveCount(3, "la lista se pinta igual");
    }

    /// <summary>
    /// Con un filtro llegado por la URL, su chip no dice «—» (que no existe) mientras las opciones aún
    /// no han llegado: dice «…», y el nombre en cuanto llegan.
    /// </summary>
    [Fact]
    public async Task El_chip_de_un_filtro_de_la_url_no_dice_que_no_existe_mientras_cargan_las_opciones()
    {
        var mediador = ConDosClientes();
        var retener = new TaskCompletionSource();
        mediador.RetenerEmpresasDeCentros = retener.Task;
        var cut = Renderizar(mediador, url: $"centros?empresa={EmpresaMontajes}");

        cut.FindAll(".chip-filtro").Select(c => c.TextContent.Trim()).Should().Equal("Empresa: …");

        await cut.InvokeAsync(() => retener.SetResult());

        cut.WaitForAssertion(() => cut.FindAll(".chip-filtro").Select(c => c.TextContent.Trim()).Should().Equal("Empresa: Montajes Norte S.L."));
    }

    [Fact]
    public void Un_Id_de_la_url_que_no_esta_entre_las_opciones_cargadas_sale_como_raya()
    {
        var cut = Renderizar(ConDosClientes(), url: $"centros?empresa={Guid.NewGuid()}");

        cut.FindAll(".chip-filtro").Select(c => c.TextContent.Trim()).Should().Equal("Empresa: —");
    }

    /// <summary>
    /// Pegaso (al día) aparece antes que Orion (con un vencido) en lo que devuelve la consulta: así se
    /// distingue el orden de grupos por peor estado del orden de primera aparición.
    /// </summary>
    private static Mediador ConPegasoPrimero()
    {
        var mediador = ConCentros(
            CentroDe("Planta Bilbao", ClientePegaso, EmpresaLimpiezas),
            CentroDe("Almacén Vigo", ClienteOrion, EmpresaMontajes, EstadoCentro.Vencido));
        mediador.ClientesSelector.AddRange([new(ClienteOrion, "Orion Cliente S.L."), new(ClientePegaso, "Pegaso Cliente S.L.")]);
        return mediador;
    }

    /// <summary>Los títulos de grupo «Por Cliente», en el orden en que se pintan.</summary>
    private static IEnumerable<string> NombresDeGrupo(IRenderedComponent<Centros> cut) =>
        cut.FindAll(".cabecera-grupo-centros").Select(g => g.GetAttribute("data-grupo-cliente")!);

    private static IEnumerable<string> RecuentosDeGrupo(IRenderedComponent<Centros> cut) =>
        cut.FindAll(".cabecera-grupo-centros-recuento").Select(r => r.TextContent.Trim());

    /// <summary>Con el orden de serie los grupos salen del peor estado al mejor, como en la maqueta.</summary>
    [Fact]
    public void Con_el_orden_de_serie_los_grupos_van_del_peor_estado_al_mejor()
    {
        var cut = Renderizar(ConPegasoPrimero(), AgruparPorClienteUrl);

        NombresDeGrupo(cut).Should().Equal("Orion Cliente S.L.", "Pegaso Cliente S.L.");
    }

    /// <summary>
    /// Ordenar por cumplimiento sigue agrupando (orden y agrupación conviven, como en la maqueta), pero los
    /// grupos salen en el orden de su primera fila: el orden pedido no se contradice.
    /// </summary>
    [Fact]
    public async Task Ordenar_por_cumplimiento_sigue_agrupando_y_los_grupos_siguen_el_orden_pedido()
    {
        var mediador = ConPegasoPrimero();
        var cut = Renderizar(mediador, AgruparPorClienteUrl);

        await cut.Find(".cabecera-columnas-centros .columna-cumplimiento-centro .cabecera-columna-orden").ClickAsync();

        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last().OrdenarPor.Should().Be(nameof(CentroListaDto.CumplimientoPorcentaje));
        DesplegableAgrupar(cut).TextContent.Trim().Should().Be("Agrupar: por cliente");
        NombresDeGrupo(cut).Should().Equal("Pegaso Cliente S.L.", "Orion Cliente S.L.");
    }

    [Fact]
    public async Task La_flecha_del_orden_no_entra_en_el_nombre_accesible()
    {
        var cut = Renderizar(ConDosClientes());
        await cut.Find(".cabecera-columnas-centros .columna-cumplimiento-centro .cabecera-columna-orden").ClickAsync();

        var boton = cut.Find(".cabecera-columnas-centros .columna-cumplimiento-centro .cabecera-columna-orden");
        boton.QuerySelector("span[aria-hidden=true]")!.TextContent.Should().Be("↑");
    }

    /// <summary>
    /// Con los grupos cerrados, «seleccionar la página» no marca filas que nadie ha visto, y plegar un grupo
    /// deselecciona sus filas: la barra de acciones en lote no apunta a lo invisible.
    /// </summary>
    [Fact]
    public async Task La_seleccion_de_la_pagina_solo_alcanza_las_filas_de_grupos_abiertos_y_plegar_deselecciona()
    {
        var cut = Renderizar(ConDosClientes(), AgruparPorClienteUrl);
        await cut.Find("header.cabecera-pagina button[aria-label='Selección múltiple']").ClickAsync(new MouseEventArgs());
        const string SeleccionarPagina = "input[aria-label='Seleccionar los centros de esta página']";

        await cut.Find(SeleccionarPagina).ChangeAsync(true);
        cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox]").Should().BeEmpty("todos los grupos nacen cerrados");

        await AbrirGruposAsync(cut);
        cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox][checked]").Should().BeEmpty("lo que estaba oculto no se marcó");
        await cut.Find(SeleccionarPagina).ChangeAsync(true);
        var filas = cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox]").Count;
        cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox][checked]").Should().HaveCount(filas);

        await cut.FindAll("button.cabecera-grupo-centros")[0].ClickAsync();
        var filasDelPrimerGrupo = filas - cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox]").Count;
        filasDelPrimerGrupo.Should().BeGreaterThan(0, "control: plegar el primer grupo oculta sus filas");
        await cut.FindAll("button.cabecera-grupo-centros")[0].ClickAsync();
        cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox][checked]").Should().HaveCount(filas - filasDelPrimerGrupo,
            "las filas del grupo plegado dejan de estar marcadas y las del otro grupo conservan su marca");
    }

    /// <summary>Marcar la página sin agrupar y agrupar después (grupos cerrados) no deja marcado lo que ya no se ve.</summary>
    [Fact]
    public async Task Agrupar_con_la_pagina_marcada_deselecciona_las_filas_que_quedan_ocultas()
    {
        var cut = Renderizar(ConDosClientes());
        await cut.Find("header.cabecera-pagina button[aria-label='Selección múltiple']").ClickAsync(new MouseEventArgs());
        await cut.Find("input[aria-label='Seleccionar los centros de esta página']").ChangeAsync(true);
        cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox][checked]").Should().NotBeEmpty("control: la página quedó marcada");

        await ElegirAgrupacionAsync(cut, "Por Cliente");
        await AbrirGruposAsync(cut);

        cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox][checked]").Should().BeEmpty();
    }
    /// <summary>
    /// x activa la selección múltiple (como en la maqueta) y marca la fila enfocada: sin grupos contraíbles, toda
    /// fila marcada está a la vista.
    /// </summary>
    [Fact]
    public async Task X_activa_la_seleccion_multiple_y_marca_la_fila_enfocada()
    {
        var cut = Renderizar(ConDosClientes());
        var atajos = cut.FindComponent<AtajosListaTeclado>();
        await cut.InvokeAsync(() => atajos.Instance.RecibirAtajo("j"));

        await cut.InvokeAsync(() => atajos.Instance.RecibirAtajo("x"));

        cut.Find("header.cabecera-pagina button[aria-label='Selección múltiple']").GetAttribute("aria-pressed").Should().Be("true");
        cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox]").Should().HaveCount(3);
        cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox][checked]").Should().ContainSingle();
    }

    /// <summary>
    /// Un Centro sin requisitos no tiene porcentaje: la barra pinta «—» y su nombre accesible no puede decir
    /// «% de cumplimiento» sin número (antes la etiqueta interpolaba el valor sin mirarlo).
    /// </summary>
    [Fact]
    public void Sin_requisitos_la_barra_del_Centro_no_anuncia_un_porcentaje()
    {
        var datos = ConDosClientes();
        datos.Centros[0] = datos.Centros[0] with { CumplimientoPorcentaje = null };

        var cut = Renderizar(datos);

        var etiquetas = cut.FindAll(".columna-cumplimiento-centro [data-pieza=barra-cumplimiento]")
            .Select(b => b.GetAttribute("aria-label")).ToList();
        etiquetas.Should().ContainSingle(e => e == "Sin requisitos");
        etiquetas.Where(e => e != "Sin requisitos").Should().OnlyContain(e => e!.StartsWith("87% de cumplimiento"));
    }

    /// <summary>
    /// Columnas de la maqueta: la Empresa tiene su columna y la barra de cumplimiento la suya, bajo sus rótulos.
    /// Sin agrupar, la segunda línea de la identidad empieza por el Cliente empresarial y sigue con el código.
    /// </summary>
    [Fact]
    public void La_fila_lleva_las_columnas_Empresa_y_Cumplimiento_y_el_Cliente_con_el_codigo_debajo_del_nombre()
    {
        var cut = Renderizar(ConDosClientes());

        var fila = cut.FindAll(".tarjeta-fila-acordeon").First(f => f.TextContent.Contains("Planta Bilbao"));
        fila.QuerySelector(".columna-empresa-centro")!.TextContent.Trim().Should().Be("Limpiezas Sur S.L.");
        fila.QuerySelector(".columna-cumplimiento-centro [data-pieza=barra-cumplimiento]")
            .Should().NotBeNull("la barra de cumplimiento vive en su columna");
        fila.QuerySelector(".tarjeta-fila-acordeon-cabecera [data-pieza=anillo]")
            .Should().BeNull("en los listados el cumplimiento es barra con cifra, no anillo");
        fila.QuerySelector(".celda-identidad-centro .tarjeta-fila-acordeon-meta")!.TextContent
            .Should().Contain("Pegaso Cliente S.L. · C-001", "sin agrupar, la segunda línea dice el Cliente y el código");
    }

    /// <summary>Agrupado «Por Cliente», el título del grupo ya dice el Cliente: la segunda línea es solo el código.</summary>
    [Fact]
    public async Task Agrupada_la_segunda_linea_de_la_fila_es_solo_el_codigo()
    {
        var cut = Renderizar(ConDosClientes(), url: AgruparPorClienteUrl);
        await AbrirGruposAsync(cut);

        var meta = cut.FindAll(".tarjeta-fila-acordeon").First(f => f.TextContent.Contains("Planta Bilbao"))
            .QuerySelector(".tarjeta-fila-acordeon-meta")!;
        meta.TextContent.Trim().Should().Be("C-001");
        meta.TextContent.Should().NotContain("Pegaso");
    }

    /// <summary>
    /// Cabecera y fila comparten las celdas en el mismo orden (con y sin selección múltiple): si no, cada valor
    /// deja de caer bajo su rótulo.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cabecera_y_fila_llevan_las_mismas_columnas_en_el_mismo_orden(bool seleccionMultiple)
    {
        var cut = Renderizar(ConDosClientes());
        if (seleccionMultiple)
            await cut.Find("header.cabecera-pagina button[aria-label='Selección múltiple']").ClickAsync();
        string[] columnas = ["celda-identidad-centro", "columna-empresa-centro", "columna-cumplimiento-centro", "celda-estado-centro"];

        var cabecera = cut.Find(".cabecera-columnas-centros");
        var fila = cut.Find(".tarjeta-fila-acordeon-cabecera");

        fila.Children.SelectMany(c => c.ClassList).Where(columnas.Contains).Should().Equal(columnas);
        cabecera.Children.Select(c => c.TextContent.Trim()).Where(t => t.Length > 0)
            .Should().Equal("Centro", "Empresa", "Cumplimiento", "Estado documental");
        cabecera.Children.Length.Should().Be(fila.Children.Length, "una celda de cabecera por cada celda de la fila");
        cabecera.QuerySelectorAll(".seleccion-centro").Length.Should().Be(seleccionMultiple ? 1 : 0);
        fila.QuerySelectorAll(".seleccion-centro").Length.Should().Be(seleccionMultiple ? 1 : 0);
    }
    // ----------------------------- Agrupación y orden viajan en la URL (D4, T20)

    [Fact]
    public async Task Elegir_Por_Cliente_lo_escribe_en_la_url_y_Sin_agrupar_lo_quita()
    {
        var cut = Renderizar(ConDosClientes());
        var navegacion = Services.GetRequiredService<NavigationManager>();
        DesplegableAgrupar(cut).TextContent.Trim().Should().Be("Agrupar: no", "la lista nace sin agrupar, como en la maqueta");
        cut.FindAll(".cabecera-grupo-centros").Should().BeEmpty();

        await ElegirAgrupacionAsync(cut, "Por Cliente");

        navegacion.Uri.Should().Contain("agrupar=cliente");
        DesplegableAgrupar(cut).TextContent.Trim().Should().Be("Agrupar: por cliente",
            "la pasada de parámetros que sigue a la navegación no puede devolver la agrupación");
        cut.FindAll(".cabecera-grupo-centros").Should().HaveCount(2);

        await ElegirAgrupacionAsync(cut, "Sin agrupar");

        navegacion.Uri.Should().NotContain("agrupar", "sin agrupar es la vista de fábrica: no deja rastro en la URL");
        DesplegableAgrupar(cut).TextContent.Trim().Should().Be("Agrupar: no");
        cut.FindAll(".cabecera-grupo-centros").Should().BeEmpty();
    }

    /// <summary>
    /// Contrato de la URL (AgrupacionDeLista): ausente es la de fábrica de Centros, sin agrupar; «no» también;
    /// «cliente» agrupa por Cliente empresarial; un valor desconocido es la de fábrica. Los grupos nacen cerrados
    /// (la maqueta los parte colapsados); sin agrupar las filas se ven siempre.
    /// </summary>
    [Theory]
    [InlineData("centros", false)]
    [InlineData("centros?agrupar=no", false)]
    [InlineData("centros?agrupar=cliente", true)]
    [InlineData("centros?agrupar=inventada", false)]
    [InlineData("centros?agrupar=", false)]
    public async Task La_url_decide_la_agrupacion_y_lo_desconocido_es_la_de_fabrica(string url, bool agrupada)
    {
        var cut = Renderizar(ConDosClientes(), url);

        cut.FindAll(".cabecera-grupo-centros").Should().HaveCount(agrupada ? 2 : 0);
        DesplegableAgrupar(cut).TextContent.Trim().Should().Be(agrupada ? "Agrupar: por cliente" : "Agrupar: no");
        if (agrupada)
        {
            cut.FindAll(".tarjeta-fila-acordeon").Should().BeEmpty("los grupos nacen cerrados, como en la maqueta");
            await AbrirGruposAsync(cut);
        }
        cut.FindAll(".tarjeta-fila-acordeon").Should().HaveCount(3, "sin agrupar las filas se ven siempre; agrupada, al abrir los grupos");
    }

    /// <summary>Con la agrupación en la URL, «Sin agrupar» quita el parámetro: la fábrica no deja rastro.</summary>
    [Fact]
    public async Task Con_la_agrupacion_en_la_url_quitarla_borra_el_parametro()
    {
        var cut = Renderizar(ConDosClientes(), AgruparPorClienteUrl);
        var navegacion = Services.GetRequiredService<NavigationManager>();

        await ElegirAgrupacionAsync(cut, "Sin agrupar");

        navegacion.Uri.Should().EndWith("centros");
        cut.FindAll(".cabecera-grupo-centros").Should().BeEmpty();
    }

    /// <summary>
    /// La agrupación se lee de la URL en cada pasada de parámetros (atrás/adelante, un enlace dentro de la
    /// pantalla) y se aplica sin volver a pedir la lista: el resumen por grupo ya vino con la página.
    /// </summary>
    [Fact]
    public void Un_cambio_de_agrupacion_en_la_url_se_aplica_sin_volver_a_pedir_la_lista()
    {
        var mediador = ConDosClientes();
        var cut = Renderizar(mediador, "centros");
        var navegacion = Services.GetRequiredService<NavigationManager>();
        cut.FindAll(".cabecera-grupo-centros").Should().BeEmpty("control positivo: llega sin agrupar");

        navegacion.NavigateTo(AgruparPorClienteUrl);

        cut.WaitForAssertion(() => cut.FindAll(".cabecera-grupo-centros").Should().HaveCount(2));
        RecuentosDeGrupo(cut).Should().Equal("· 2", "· 1");
        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Should().ContainSingle();
    }

    /// <summary>La agrupación es vista, no filtro: «Quitar filtros» limpia los filtros y la deja como estaba.</summary>
    [Fact]
    public async Task Limpiar_todo_no_toca_la_agrupacion()
    {
        var cut = Renderizar(ConDosClientes(), "centros?agrupar=cliente&q=planta");
        var navegacion = Services.GetRequiredService<NavigationManager>();

        await cut.Find(".limpiar-filtros-barra").ClickAsync();

        navegacion.Uri.Should().NotContain("q=", "control positivo: sí limpió el filtro");
        navegacion.Uri.Should().Contain("agrupar=cliente");
        DesplegableAgrupar(cut).TextContent.Trim().Should().Be("Agrupar: por cliente");
    }

    /// <summary>La página pide siempre el resumen por grupo: agrupar y desagrupar no vuelve a pedir la lista.</summary>
    [Theory]
    [InlineData("centros")]
    [InlineData("centros?agrupar=cliente")]
    public void La_pagina_pide_siempre_el_resumen_por_grupo(string url)
    {
        var mediador = ConDosClientes();

        Renderizar(mediador, url);

        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Should().OnlyContain(q => q.ConResumenPorGrupo,
            "agrupar y desagrupar no vuelve a pedir la lista, así que el resumen tiene que haber venido ya");
    }
    [Fact]
    public async Task El_orden_por_cumplimiento_se_escribe_en_la_url_con_su_sentido()
    {
        var cut = Renderizar(ConDosClientes());
        var navegacion = Services.GetRequiredService<NavigationManager>();

        await cut.Find(".cabecera-columnas-centros .columna-cumplimiento-centro .cabecera-columna-orden").ClickAsync();
        navegacion.Uri.Should().EndWith("orden=cumplimiento");

        await cut.Find(".cabecera-columnas-centros .columna-cumplimiento-centro .cabecera-columna-orden").ClickAsync();
        navegacion.Uri.Should().EndWith("orden=cumplimiento-desc");
    }

    /// <summary>Recargar o compartir el enlace reproduce la vista: sin agrupar y con el orden pedido, en UNA consulta.</summary>
    [Fact]
    public void Un_enlace_con_agrupacion_y_orden_reproduce_la_vista_con_una_sola_consulta()
    {
        var mediador = ConDosClientes();

        var cut = Renderizar(mediador, "centros?agrupar=cliente&orden=cumplimiento-desc");

        DesplegableAgrupar(cut).TextContent.Trim().Should().Be("Agrupar: por cliente");
        cut.FindAll(".cabecera-grupo-centros").Should().HaveCount(2);
        var consultas = mediador.Enviadas.OfType<ObtenerCentrosQuery>().ToList();
        consultas.Should().ContainSingle("la carga inicial ya lee el orden de la URL; la primera pasada de parámetros no la repite");
        (consultas[0].OrdenarPor, consultas[0].Descendente).Should().Be((nameof(CentroListaDto.CumplimientoPorcentaje), true));
    }

    [Fact]
    public void Un_orden_desconocido_en_la_url_deja_el_orden_de_catalogo()
    {
        var mediador = ConDosClientes();

        Renderizar(mediador, "centros?orden=nombre");

        var consulta = mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last();
        (consulta.OrdenarPor, consulta.Descendente).Should().Be((nameof(CentroListaDto.Estado), true),
            "sin orden en la URL manda el de serie de la maqueta: el estado más grave primero");
    }

    /// <summary>
    /// El orden por cumplimiento se pide desde el rótulo de su columna (maqueta aprobada), no desde la barra de
    /// filtros; pulsarlo otra vez invierte el sentido.
    /// </summary>
    [Fact]
    public async Task El_rotulo_Cumplimiento_ordena_y_volver_a_pulsarlo_invierte_el_sentido()
    {
        var mediador = ConDosClientes();
        var cut = Renderizar(mediador);
        cut.FindAll(".barra-filtros-pastillas button").Should().NotContain(b => b.TextContent.Contains("Cumplimiento"),
            "el orden ya no vive en la barra de filtros");

        await cut.Find(".cabecera-columnas-centros .columna-cumplimiento-centro .cabecera-columna-orden").ClickAsync();
        var primera = mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last();
        await cut.Find(".cabecera-columnas-centros .columna-cumplimiento-centro .cabecera-columna-orden").ClickAsync();
        var segunda = mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last();

        (primera.OrdenarPor, primera.Descendente).Should().Be((nameof(CentroListaDto.CumplimientoPorcentaje), false));
        (segunda.OrdenarPor, segunda.Descendente).Should().Be((nameof(CentroListaDto.CumplimientoPorcentaje), true));
        cut.Find(".cabecera-columnas-centros .columna-cumplimiento-centro .cabecera-columna-orden").GetAttribute("aria-pressed").Should().Be("true");
    }

    /// <summary>
    /// Orion tiene 22 Centros y el último, el único vencido, cae en la segunda página; después va Pegaso. En la
    /// primera página (20 filas, todas de Orion) el título del grupo dice cuántas filas hay AQUÍ, y que son de
    /// esta página: no es el total de Orion.
    /// </summary>
    [Fact]
    public async Task Con_dos_paginas_el_recuento_del_grupo_dice_que_es_de_esta_pagina()
    {
        var mediador = ConCentros(
        [
            .. Enumerable.Range(1, 21).Select(i => CentroDe($"Orion {i:00}", ClienteOrion, EmpresaMontajes)),
            CentroDe("Orion 22", ClienteOrion, EmpresaMontajes, EstadoCentro.Vencido),
            CentroDe("Planta Bilbao", ClientePegaso, EmpresaLimpiezas),
        ]);

        var cut = Renderizar(mediador, AgruparPorClienteUrl);
        await AbrirGruposAsync(cut);

        NombresDeGrupo(cut).Should().Equal(["Orion Cliente S.L."], "Pegaso no tiene ninguna fila en esta página");
        RecuentosDeGrupo(cut).Should().Equal("· 20 en esta página");
        cut.FindAll(".tarjeta-fila-acordeon").Should().HaveCount(20, "control: las filas son las de la página");
        cut.FindAll(".tarjeta-fila-acordeon.fila-tintada-peligro").Should().BeEmpty("control: ninguna fila de esta página está vencida");
    }

    /// <summary>
    /// Con el orden de serie manda el peor del grupo ENTERO: Pegaso aparece primero y sus filas visibles son tan
    /// vigentes como las de Orion, pero Orion tiene un vencido en la segunda página y sale delante.
    /// </summary>
    [Fact]
    public void El_orden_de_serie_de_los_grupos_usa_el_peor_del_grupo_entero_y_no_el_de_la_pagina()
    {
        var mediador = ConCentros(
        [
            CentroDe("Planta Bilbao", ClientePegaso, EmpresaLimpiezas),
            .. Enumerable.Range(1, 19).Select(i => CentroDe($"Orion {i:00}", ClienteOrion, EmpresaMontajes)),
            CentroDe("Orion 20", ClienteOrion, EmpresaMontajes, EstadoCentro.Vencido),
        ]);

        var cut = Renderizar(mediador, AgruparPorClienteUrl);

        NombresDeGrupo(cut).Should().Equal("Orion Cliente S.L.", "Pegaso Cliente S.L.");
        RecuentosDeGrupo(cut).Should().Equal("· 19 en esta página", "· 1 en esta página");
    }

    /// <summary>Con el grupo entero en la página el recuento solo dice el total del grupo.</summary>
    [Fact]
    public void Con_una_sola_pagina_el_recuento_dice_el_total_del_grupo()
    {
        var cut = Renderizar(ConDosClientes(), AgruparPorClienteUrl);

        RecuentosDeGrupo(cut).Should().Equal("· 2", "· 1");
    }

    private static string EstadoDeLaFila(IRenderedComponent<Centros> cut, string nombre) =>
        cut.FindAll(FilaDeCentro).First(f => f.TextContent.Contains(nombre)).QuerySelector(".celda-estado-centro .estado-fila")!.TextContent;

    /// <summary>
    /// Guardar un documento desde el acordeón refresca SOLO esa fila, sin volver a pedir la página: si el Centro
    /// cambia de estado, su pastilla cambia con él.
    /// </summary>
    [Fact]
    public async Task Refrescar_una_fila_en_sitio_corrige_su_estado_sin_recargar_la_pagina()
    {
        var mediador = ConDosClientes();
        var cut = Renderizar(mediador);
        await cut.Find("button[data-keytip=E]").ClickAsync();
        var vencido = mediador.Centros.Single(c => c.Estado == EstadoCentro.Vencido);
        var acordeon = cut.FindComponents<Bunit.TestDoubles.Stub<AcordeonAsignacionesCentro>>()
            .Single(a => a.Instance.Parameters.Get(p => p.CentroId) == vencido.Id);
        EstadoDeLaFila(cut, vencido.Nombre).Should().Contain("Vencido", "control positivo");
        var consultasDePagina = mediador.Enviadas.OfType<ObtenerCentrosQuery>().Count(q => q.CentroId is null);

        mediador.Centros[mediador.Centros.IndexOf(vencido)] = vencido with { Estado = EstadoCentro.Vigente };
        await cut.InvokeAsync(() => acordeon.Instance.Parameters.Get(p => p.OnCambio).InvokeAsync());

        EstadoDeLaFila(cut, vencido.Nombre).Should().Contain("Vigente").And.NotContain("Vencido");
        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Count(q => q.CentroId is null).Should().Be(consultasDePagina,
            "control: fue el refresco de una fila, no una recarga de la página");
    }

    /// <summary>
    /// El otro camino del refresco en sitio: el panel de la vista rápida guarda sin pasar por la página y avisa
    /// por <c>ContextWorkspaceService.OnEntidadGuardada</c>. Un Centro que pasa de Vencido a Vigente cambia su
    /// pastilla y sigue en su grupo y en su sitio, sin volver a pedir la página.
    /// </summary>
    [Fact]
    public async Task Guardar_un_Centro_en_el_panel_corrige_su_estado_y_la_fila_no_se_mueve()
    {
        var mediador = ConDosClientes();
        var cut = Renderizar(mediador, AgruparPorClienteUrl);
        await AbrirGruposAsync(cut);
        var vencido = mediador.Centros.Single(c => c.Estado == EstadoCentro.Vencido);
        string[] CabecerasYFilas() => cut
            .FindAll(".lista-filas-acordeon .cabecera-grupo-centros, .lista-filas-acordeon .enlace-nombre-fila")
            .Select(e => e.TextContent.Trim()).ToArray();
        var ordenAntes = CabecerasYFilas();
        ordenAntes.Should().Contain(vencido.Nombre, "control: la fila del Centro vencido se ve");
        ordenAntes[0].Should().StartWith("Orion Cliente S.L.", "control: el primer grupo es el del Centro vencido");
        EstadoDeLaFila(cut, vencido.Nombre).Should().Contain("Vencido", "control positivo");
        var consultasDePagina = mediador.Enviadas.OfType<ObtenerCentrosQuery>().Count(q => q.CentroId is null);
        var consultasDeLaFila = mediador.Enviadas.OfType<ObtenerCentrosQuery>().Count(q => q.CentroId == vencido.Id);

        mediador.Centros[mediador.Centros.IndexOf(vencido)] = vencido with { Estado = EstadoCentro.Vigente };
        await cut.InvokeAsync(() => Services.GetRequiredService<ContextWorkspaceService>()
            .NotificarEntidadGuardada(EntidadWorkspace.Centro, vencido.Id));

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerCentrosQuery>().Count(q => q.CentroId == vencido.Id)
            .Should().Be(consultasDeLaFila + 1, "barrera: el aviso del panel volvió a pedir esa fila"));
        cut.WaitForAssertion(() => EstadoDeLaFila(cut, vencido.Nombre).Should().Contain("Vigente").And.NotContain("Vencido"));
        CabecerasYFilas().Should().Equal(ordenAntes, "la fila sigue en su grupo y en su sitio hasta la siguiente carga");
        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Count(q => q.CentroId is null).Should().Be(consultasDePagina,
            "control: fue el refresco de una fila, no una recarga de la página");
    }

    // ------------------------------------------------- agrupación por Cliente empresarial

    /// <summary>
    /// Lista 1:1 con la maqueta: de serie, sin agrupar y sin ningún título de grupo; las filas salen en el orden
    /// de la consulta.
    /// </summary>
    [Fact]
    public void De_serie_la_lista_no_se_agrupa()
    {
        var cut = Renderizar(ConDosClientes());

        cut.FindAll(".cabecera-grupo-centros").Should().BeEmpty("la maqueta nace sin agrupar");
        cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Select(b => b.TextContent.Trim())
            .Should().Equal("Almacén Vigo", "Planta Murcia", "Planta Bilbao");
        DesplegableAgrupar(cut).TextContent.Trim().Should().Be("Agrupar: no");
    }

    /// <summary>
    /// «Agrupar: Por Cliente» (agrupar=cliente): un título por Cliente empresarial, con cuántos Centros suyos hay
    /// en la página, y debajo sus filas. Es un botón con aria-expanded: el grupo se pliega, y nace cerrado.
    /// </summary>
    [Fact]
    public async Task Agrupar_por_Cliente_pone_un_titulo_por_Cliente_con_su_recuento_y_las_filas_debajo()
    {
        var cut = Renderizar(ConDosClientes(), AgruparPorClienteUrl);

        NombresDeGrupo(cut).Should().Equal("Orion Cliente S.L.", "Pegaso Cliente S.L.");
        RecuentosDeGrupo(cut).Should().Equal("· 2", "· 1");
        cut.FindAll(".cabecera-grupo-centros").Should().OnlyContain(t => t.LocalName == "button" && t.GetAttribute("aria-expanded") == "false",
            "los grupos nacen cerrados");
        cut.FindAll(".grupo-lista, .grupo-lista-cabecera").Should().BeEmpty();
        await AbrirGruposAsync(cut);
        cut.FindAll(".cabecera-grupo-centros").Should().OnlyContain(t => t.GetAttribute("aria-expanded") == "true");
        cut.FindAll(".lista-filas-acordeon .cabecera-grupo-centros, .lista-filas-acordeon .enlace-nombre-fila")
            .Select(e => e.ClassList.Contains("cabecera-grupo-centros") ? "#" + e.GetAttribute("data-grupo-cliente") : e.TextContent.Trim())
            .Should().Equal("#Orion Cliente S.L.", "Almacén Vigo", "Planta Murcia", "#Pegaso Cliente S.L.", "Planta Bilbao");
        DesplegableAgrupar(cut).TextContent.Trim().Should().Be("Agrupar: por cliente");
    }

    /// <summary>
    /// La pastilla «Agrupar» va en la barra de filtros, antes de «Expandir todo», y ofrece «Sin agrupar» y
    /// «Por Cliente», con la vigente marcada.
    /// </summary>
    [Fact]
    public async Task La_pastilla_Agrupar_va_antes_de_Expandir_todo_y_ofrece_Sin_agrupar_y_Por_Cliente()
    {
        var cut = Renderizar(ConDosClientes());

        var agrupar = DesplegableAgrupar(cut);
        var expandir = cut.Find("button[data-keytip=E]");
        agrupar.CompareDocumentPosition(expandir).HasFlag(AngleSharp.Dom.DocumentPositions.Following).Should().BeTrue();
        agrupar.Closest(".barra-filtros-pastillas").Should().NotBeNull();
        cut.FindAll(".segmentado-lista").Should().BeEmpty();

        await agrupar.ClickAsync();

        var opciones = cut.FindAll("[role=menuitemradio]");
        opciones.Select(o => o.TextContent.Trim()).Should().Equal("Sin agrupar", "Por Cliente");
        opciones.Select(o => o.GetAttribute("aria-checked")).Should().Equal("true", "false");
    }

    /// <summary>«Expandir todo» abre el desplegable de cada fila que lo tiene; «Contraer todo» lo cierra.</summary>
    [Fact]
    public async Task Expandir_todo_abre_las_filas_con_desplegable_y_Contraer_todo_las_cierra()
    {
        var cut = Renderizar(ConDosClientes());
        cut.FindAll(".boton-expandir-fila").Should().HaveCount(2, "solo las filas con algo que desplegar llevan chevron: Bilbao está al día");

        await cut.Find("button[data-keytip=E]").ClickAsync();

        cut.FindAll(".boton-expandir-fila").Select(b => b.GetAttribute("aria-expanded")).Should().Equal("true", "true");
        cut.FindAll(".tarjeta-fila-acordeon-contenido").Should().HaveCount(2);
        cut.Find("button[data-keytip=E]").TextContent.Trim().Should().Be("Contraer todo");

        await cut.Find("button[data-keytip=E]").ClickAsync();

        cut.FindAll(".boton-expandir-fila").Select(b => b.GetAttribute("aria-expanded")).Should().Equal("false", "false");
        cut.FindAll(".tarjeta-fila-acordeon-contenido").Should().BeEmpty();
    }

    /// <summary>
    /// Con la selección múltiple activa cada fila lleva su casilla y la cabecera la de «Seleccionar los de esta
    /// página»: la barra de lote actúa sobre filas que el usuario ve.
    /// </summary>
    [Fact]
    public async Task Con_seleccion_multiple_cada_fila_y_la_cabecera_llevan_su_casilla()
    {
        var cut = Renderizar(ConDosClientes());

        await cut.Find("header.cabecera-pagina button[aria-label='Selección múltiple']").ClickAsync();

        cut.FindAll(".tarjeta-fila-acordeon input[type=checkbox]").Should().HaveCount(3);
        cut.FindAll(".cabecera-columnas-centros input[type=checkbox]").Should().ContainSingle();
    }
    /// <summary>Filas con problema: vencido, falta documentación o bloqueo → peligro; urgente → aviso; el resto, sin tinte.</summary>
    [Theory]
    [InlineData(EstadoCentro.Vencido, "fila-tintada-peligro")]
    [InlineData(EstadoCentro.Faltante, "fila-tintada-peligro")]
    [InlineData(EstadoCentro.Bloqueado, "fila-tintada-peligro")]
    [InlineData(EstadoCentro.Urgente, "fila-tintada-aviso")]
    [InlineData(EstadoCentro.Proximo, null)]
    [InlineData(EstadoCentro.Vigente, null)]
    public void Las_filas_con_problema_van_tintadas_por_su_estado(EstadoCentro estado, string? tinte)
    {
        var cut = Renderizar(ConCentros(Centro("Centro Norte", estado)));

        var clases = cut.Find(".tarjeta-fila-acordeon").ClassList;
        clases.Where(c => c.StartsWith("fila-tintada-", StringComparison.Ordinal)).Should().Equal(tinte is null ? [] : [tinte]);
    }

    /// <summary>j/k recorren las filas en el orden en que se pintan: agrupada, las de cada grupo seguidas.</summary>
    [Fact]
    public async Task J_y_k_recorren_las_filas_en_el_orden_en_que_se_pintan()
    {
        var cut = Renderizar(ConDosClientes(), AgruparPorClienteUrl);
        await AbrirGruposAsync(cut);
        var atajos = cut.FindComponent<AtajosListaTeclado>();

        for (var i = 0; i < 3; i++)
            await cut.InvokeAsync(() => atajos.Instance.RecibirAtajo("j"));
        cut.Find(".tarjeta-fila-acordeon.fila-enfocada").TextContent.Should().Contain("Planta Bilbao");

        await cut.InvokeAsync(() => atajos.Instance.RecibirAtajo("k"));
        cut.Find(".tarjeta-fila-acordeon.fila-enfocada").TextContent.Should().Contain("Planta Murcia");
    }

    [Fact]
    public void La_lista_tiene_una_cabecera_de_columnas_sin_roles_de_tabla()
    {
        var cut = Renderizar(ConCentros(Centro("Centro Norte")));

        var cabecera = cut.Find(".cabecera-columnas-centros");
        cabecera.TextContent.Should().Contain("Centro").And.Contain("Empresa").And.Contain("Cumplimiento").And.Contain("Estado documental");
        // La Visita no tiene columna (la maqueta la deja en la segunda línea del Centro), ni vencidos y próximos
        // (son el motivo bajo la pastilla de estado).
        cabecera.TextContent.Should().NotContain("Visita").And.NotContain("Venc.").And.NotContain("Próx.");
        cabecera.QuerySelectorAll(".cabecera-columnas-centros-indicadores").Should().BeEmpty();
        cabecera.GetAttribute("role").Should().BeNull("no es una tabla: la fila se despliega");
        cut.Markup.IndexOf("cabecera-columnas-centros", StringComparison.Ordinal)
            .Should().BeLessThan(cut.Markup.IndexOf("lista-filas-acordeon", StringComparison.Ordinal));
    }
    /// <summary>
    /// Un clic en cualquier punto de la fila abre la vista rápida. Se pulsa una celda sin controles (la
    /// de la Empresa): el clic sube a la fila, que es quien lo atiende.
    /// </summary>
    [Fact]
    public async Task Un_clic_en_la_fila_abre_la_vista_rapida_del_centro()
    {
        var centro = Centro("Centro Norte");
        var cut = Renderizar(ConCentros(centro));
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        cut.Find(".tarjeta-fila-acordeon-cabecera").ClassList.Should().Contain("fila-pulsable");

        await cut.Find(".tarjeta-fila-acordeon-cabecera .columna-empresa-centro").ClickAsync(new MouseEventArgs());

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Centro, centro.Id, "Centro Norte", "informacion"));
    }

    /// <summary>
    /// La casilla (que reacciona al cambio, no al clic) y el icono 360 (que navega el navegador) no
    /// tienen manejador de clic propio y cortan la subida: bUnit lo dice con «nadie recibe este clic».
    /// Sin el corte, el clic llegaría a la fila —que sí lo atiende— y no habría excepción. El corte del
    /// desplegable, que tiene manejador propio, solo lo prueba el E2E
    /// (<c>CentrosFilaSinMenuE2ETests</c>): bUnit queda en verde aunque se quite.
    /// Por lo mismo, el de la pastilla de visitas no tiene prueba: bUnit no lo ve y la siembra del E2E
    /// no garantiza un Centro con visita.
    /// </summary>
    [Theory]
    [InlineData("input[aria-label='Seleccionar el centro Centro Norte']")]

    public async Task La_casilla_y_el_icono_360_cortan_el_clic_antes_de_la_fila(string selector)
    {
        var cut = Renderizar(ConCentros(Centro("Centro Norte")));
        await cut.Find("header.cabecera-pagina button[aria-label='Selección múltiple']").ClickAsync(new MouseEventArgs());

        var clic = () => cut.Find(".lista-filas-acordeon " + selector).ClickAsync(new MouseEventArgs());

        await clic.Should().ThrowAsync<MissingEventHandlerException>();
        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().BeNull();
    }

    /// <summary>
    /// Tecla «e»: la vista rápida de la fila enfocada, ya en edición. La petición queda en el servicio
    /// para que el panel la atienda (y solo para esa ficha).
    /// </summary>
    [Fact]
    public async Task La_tecla_e_abre_la_vista_rapida_de_la_fila_enfocada_pidiendo_edicion()
    {
        var centro = Centro("Centro Norte");
        var cut = Renderizar(ConCentros(centro));
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        var atajos = cut.FindComponent<AtajosListaTeclado>().Instance;

        await cut.InvokeAsync(() => atajos.RecibirAtajo("e"));
        workspace.FrameActual.Should().BeNull("sin fila enfocada ni panel abierto, «e» no tiene qué editar");

        await cut.InvokeAsync(() => atajos.RecibirAtajo("j"));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("e"));

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Centro, centro.Id, "Centro Norte", "informacion"));
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Centro, centro.Id).Should().BeTrue("la edición quedó pedida para esa ficha");
    }

    /// <summary>
    /// Sin fila enfocada, «e» edita la ficha que esté abierta, aunque su Centro no esté en la página (el
    /// filtro lo dejó fuera o la lista está vacía): el nombre sale del frame abierto.
    /// </summary>
    [Fact]
    public async Task La_tecla_e_sin_fila_enfocada_edita_la_ficha_abierta_aunque_no_este_en_la_lista()
    {
        var fueraDeLaLista = Guid.NewGuid();
        var cut = Renderizar(ConCentros());
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Centro, fueraDeLaLista, "Planta Bilbao", "requisitos"));

        await cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo("e"));

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Centro, fueraDeLaLista, "Planta Bilbao", "informacion"));
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Centro, fueraDeLaLista).Should().BeTrue();
    }

    [Fact]
    public async Task El_nombre_de_la_fila_abre_el_panel_del_centro_y_no_un_segundo_drawer()
    {
        // Pieza 6: en Centros la vista previa ES el panel del Context Workspace, que ya existe; el contrato
        // prohíbe sumarle un PreviewDrawer.
        var cut = Renderizar(ConCentros(Centro("Centro Norte")));
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();

        workspace.EstaAbierto.Should().BeFalse("control: cerrado al inicio");
        await cut.Find(".celda-identidad-centro .enlace-nombre-fila").ClickAsync(new MouseEventArgs());

        workspace.EstaAbierto.Should().BeTrue("el nombre abre el panel del centro");
        cut.FindAll("[class*='drawer-preview']").Should().BeEmpty("no hay un segundo drawer de vista previa");
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    public void El_pie_siempre_aparece_y_la_navegacion_solo_con_mas_de_una_pagina(int centros, bool conPaginador)
    {
        var cut = Renderizar(ConCentros(Enumerable.Range(1, centros).Select(i => Centro($"Centro {i:00}")).ToArray()));

        var navegacion = cut.FindAll(".paginador-inicio button");
        navegacion.Should().HaveCount(conPaginador ? 2 : 0, "la navegación solo existe con más de una página");
        if (conPaginador)
            navegacion[0].HasAttribute("disabled").Should().BeTrue("estamos en la primera página");
        cut.Find(".paginador-opciones-tamano").Should().NotBeNull();
        var tarjeta = cut.Find(".tarjeta-listado");
        tarjeta.QuerySelector(".tarjeta-listado-contenido .cabecera-columnas-centros").Should().NotBeNull();
        tarjeta.QuerySelector(".tarjeta-listado-contenido .lista-filas-acordeon").Should().NotBeNull();
        tarjeta.QuerySelector(".tarjeta-listado-pie .paginador-centro .leyenda-atajos-lista").Should().NotBeNull();
    }

    [Fact]
    public async Task El_pie_ofrece_tamanos_y_cambiarlos_vuelve_a_pedir_con_ese_tamano()
    {
        var mediador = ConCentros(Enumerable.Range(1, 21).Select(i => Centro($"Centro {i:00}")).ToArray());
        var cut = Renderizar(mediador);

        await cut.FindAll(".paginador-opciones-tamano button").Single(b => b.TextContent.Trim() == "50").ClickAsync();

        mediador.Enviadas.OfType<ObtenerCentrosQuery>().Last().TamanoPagina.Should().Be(50);
    }
}
