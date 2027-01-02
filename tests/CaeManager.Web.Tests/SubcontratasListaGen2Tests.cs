using CaeManager.Infrastructure.Identity;
using Bunit;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Subcontratas;
using CaeManager.Application.Subcontratas.Commands.CrearSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EliminarSubcontratas;
using CaeManager.Application.Subcontratas.Commands.RestaurarSubcontrata;
using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontratas;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Tenants;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Features.Subcontratas.Pages;
using AngleSharp.Dom;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Lista de Subcontratas contra su mockup Gen 2 («Subcontratas TALVEG.dc.html»).
/// Cubre lo que el rediseño añadió o cambió; lo que ya existía y se conserva
/// —vacío por filtro, su copia en singular— lo sigue probando
/// <see cref="SubcontratasVacioPorFiltroTests"/>.
///
/// <para>
/// Patrón de listados sin menú «⋯» (2026-10-08): un clic en la fila, su nombre o Enter abren
/// la vista rápida —el panel del Context Workspace—, el icono 360 del final de la fila lleva
/// a la página Subcontrata 360 y la baja solo vive en la selección múltiple. Lo que enseñaba
/// la vista previa antigua lo prueba ahora <see cref="Subcontrata360Gen2Tests"/> en el panel.
/// </para>
/// </summary>
public partial class SubcontratasListaGen2Tests : BunitContext
{
    /// <summary>La página monta AtajosListaTeclado, que importa ./js/atajos-lista.js.</summary>
    public SubcontratasListaGen2Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        // Los textos de Subcontratas salen de IStringLocalizer<TextosSubcontratas>.
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    private sealed class MediatorFalso : IMediator
    {
        public IReadOnlyList<SubcontrataListaDto> Subcontratas { get; init; } = [];
        public int? EliminadosForzados { get; set; }

        /// <summary>El lote devuelve qué ids cayeron, como el handler real (los tests anteriores a «Deshacer» solo fijan el recuento).</summary>
        public bool LoteDevuelveIds { get; set; }
        public bool FallarSelector { get; set; }
        public Task? RetenerSelector { get; init; }
        public IReadOnlyList<EmpresaSelectorDto> Empresas { get; init; } = [];
        public IReadOnlyList<ClienteSelectorDto> Clientes { get; init; } = [];

        public ListaSegura<object> Enviadas { get; } = [];
        /// <summary>Por defecto, un usuario mono-Tenant: sin selector ni cabecera de empresa gestionada.</summary>
        public List<ClienteAutorizadoDto> Autorizados { get; } = [new(Guid.NewGuid(), "Propia", EsOrigen: true)];
        /// <summary>Si se fija, la respuesta de la lista de Tenants autorizados espera a esta tarea (mediador asíncrono).</summary>
        public Task? RetenerAutorizados { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (request is ObtenerClientesAutorizadosQuery && RetenerAutorizados is { } espera)
                await espera;
            if (request is ObtenerEmpresasParaSelectorQuery && RetenerSelector is { } selector)
                await selector;
            return (TResponse)(request switch
            {
                ObtenerPerfilVocabularioActualQuery => (object)PerfilVocabularioTenant.Consultora,
                // Sin documento que devolver: basta para observar qué se pidió abrir.
                CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId.ObtenerDocumentoPorIdQuery => null!,
                ObtenerClientesAutorizadosQuery => Autorizados,
                ObtenerSubcontratasQuery q => FiltrarPorBusqueda(q),
                ObtenerEmpresasParaSelectorQuery when FallarSelector => throw new InvalidOperationException(),
                ObtenerEmpresasParaSelectorQuery => Empresas,
                ObtenerClientesParaSelectorQuery => Clientes,
                EliminarSubcontratasCommand lote => Result.Exito(new ResultadoEliminacionLoteDto(EliminadosForzados ?? lote.Ids.Count, [], LoteDevuelveIds ? lote.Ids : null)),
                RestaurarSubcontrataCommand => Result.Exito(),
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            });
        }

        /// <summary>
        /// Filtra por <c>Busqueda</c> como lo haría el handler (razón social,
        /// sin distinguir mayúsculas): si la pantalla no enviara lo escrito en
        /// <c>?q=</c>, recibiría la lista entera y el conteo lo delataría.
        /// </summary>
        private ResultadoPaginado<SubcontrataListaDto> FiltrarPorBusqueda(ObtenerSubcontratasQuery q)
        {
            // El filtro por id y la paginación, como el handler: «la fila se refresca tras guardar
            // en la vista rápida» pide UNA fila y se prueba desde la página 2.
            var coincidentes = Subcontratas
                .Where(s => q.SubcontrataId is null || s.Id == q.SubcontrataId)
                .Where(s => q.Busqueda is null || TextoDeBusqueda.Contiene(s.RazonSocial, q.Busqueda))
                .Where(s => q.NivelServicio is null || s.NivelServicio == q.NivelServicio)
                .ToList();
            // Como el handler: los recuentos de la franja se cuentan ANTES de filtrar por estado, con Pendiente y el
            // vencido que solo avisa (la clave del listado de Empresas, decisión D-1).
            static int Clave(SubcontrataListaDto s) => s.VencidoSinBloqueo
                ? CaeManager.Application.Documentos.EstadoDocumentalFiltro.ClaveVencidoSinBloqueo
                : CaeManager.Application.Documentos.EstadoDocumentalFiltro.ClaveOrdenConFaltantes(s.EstadoDocumental);
            var recuentos = q.ConRecuentosPorEstado
                ? CaeManager.Application.Documentos.EstadoDocumentalFiltro.RecuentosPorEstado(coincidentes
                    .GroupBy(Clave)
                    .ToDictionary(g => g.Key, g => g.Count()), incluirFaltantes: true)
                : null;
            var claves = CaeManager.Application.Documentos.EstadoDocumentalFiltro.ClavesDeOrden(q.EstadoDocumental, incluirFaltantes: true);
            coincidentes = coincidentes
                .Where(s => claves is null || claves.Contains(Clave(s)))
                .ToList();
            var pagina = coincidentes.Skip((q.Pagina - 1) * q.TamanoPagina).Take(q.TamanoPagina).ToList();
            return new ResultadoPaginado<SubcontrataListaDto>(pagina, coincidentes.Count, q.Pagina, q.TamanoPagina)
            {
                RecuentosPorEstado = recuentos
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

    private static IncidenciaSubcontrataDto Incidencia(string descripcion, EstadoDocumento estado) =>
        new(descripcion, estado, null, null, null);

    private static SubcontrataListaDto Subcontrata(
        string razonSocial, Guid? id = null, int? cumplimiento = 100,
        IReadOnlyList<IncidenciaSubcontrataDto>? vencidas = null,
        IReadOnlyList<IncidenciaSubcontrataDto>? proximas = null,
        NivelServicioSubcontrata nivel = NivelServicioSubcontrata.Gestionada,
        IReadOnlyList<IncidenciaSubcontrataDto>? sinConfirmar = null,
        EstadoDocumento estado = EstadoDocumento.Vigente, bool vencidoSinBloqueo = false,
        IReadOnlyList<IncidenciaDocumentalDto>? incidenciasDeEmpresa = null, IReadOnlyList<string>? faltantes = null,
        int trabajadoresBloqueados = 0) => new(
        id ?? Guid.NewGuid(), razonSocial, "B-20.774.115", new DateTime(2021, 4, 10, 0, 0, 0, DateTimeKind.Utc),
        nivel, cumplimiento, new RecuentosSubcontrataDto(vencidas ?? [], proximas ?? []) { SinConfirmar = sinConfirmar ?? [] })
        {
            // Decisión D-1: el estado de la fila es el de la documentación de Empresa de la Subcontrata, no el de sus Trabajadores.
            EstadoDocumental = estado,
            VencidoSinBloqueo = vencidoSinBloqueo,
            Incidencias = incidenciasDeEmpresa ?? [],
            DocumentosFaltantes = faltantes ?? [],
            TrabajadoresBloqueados = trabajadoresBloqueados
        };

    private static IncidenciaDocumentalDto DeEmpresa(string tipo, EstadoDocumento estado, DateOnly? vence = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), tipo, estado, vence);

    private SeleccionEmpresaGestionadaDePrueba Seleccion { get; set; } = new();

    /// <param name="busqueda">Valor del filtro de texto que llega por la URL (?q=).</param>
    private IRenderedComponent<Subcontratas> Renderizar(MediatorFalso mediador, string? busqueda = null, string? url = null)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => Seleccion);
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddScoped<IValidator<CrearSubcontrataCommand>>(_ => new InlineValidator<CrearSubcontrataCommand>());

        // El filtro es [SupplyParameterFromQuery]: se llega a él navegando, no
        // pasándolo como parámetro de componente.
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo(url ?? (busqueda is null ? "subcontratas" : "subcontratas?q=" + Uri.EscapeDataString(busqueda)));

        return Render<Subcontratas>();
    }

    [Fact]
    public async Task La_primera_consulta_usa_la_busqueda_recibida_mientras_se_cargaba_el_selector()
    {
        var empresa = new EmpresaSelectorDto(Guid.NewGuid(), "Obras del Ebro S.L.");
        var selector = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = new MediatorFalso { Empresas = [empresa], RetenerSelector = selector.Task };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerEmpresasParaSelectorQuery>().Should().ContainSingle());
        var navegacion = Services.GetRequiredService<NavigationManager>();
        await cut.InvokeAsync(() => navegacion.NavigateTo($"subcontratas?q=Obras&contratadapor={empresa.Id}"));
        cut.WaitForState(() => cut.Instance.TerminoBusquedaInicial == "Obras");
        cut.FindAll("a[data-keytip=X]").Should().BeEmpty();

        selector.SetResult();
        cut.WaitForAssertion(() => cut.Find("a[data-keytip=X]").GetAttribute("href").Should().Contain("q=Obras"));
        var consulta = mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Should().ContainSingle().Which;
        consulta.Busqueda.Should().Be("Obras");
        consulta.ContratadaPorEmpresaId.Should().Be(empresa.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Si_falla_el_selector_se_conserva_la_Empresa_contratante_hasta_reintentar_o_quitarla(bool reintentar)
    {
        var empresa = new EmpresaSelectorDto(Guid.NewGuid(), "Obras del Ebro S.L.");
        var mediador = new MediatorFalso { Empresas = [empresa], FallarSelector = true };
        var criterio = $"contratadapor={empresa.Id}";
        var cut = Renderizar(mediador, url: $"subcontratas?{criterio}");
        var navegacion = Services.GetRequiredService<NavigationManager>();

        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Should().BeEmpty();
        navegacion.Uri.Should().Contain(criterio);
        cut.Find("a[data-keytip=X]").GetAttribute("href").Should().Contain(criterio);
        cut.Find(".estado-vacio-accion button").Click();
        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Should().BeEmpty();

        if (reintentar)
        {
            mediador.FallarSelector = false;
            cut.Find(".estado-vacio-accion button").Click();
            mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Should().ContainSingle()
                .Which.ContratadaPorEmpresaId.Should().Be(empresa.Id);
            cut.Find(".chip-filtro").TextContent.Should().Contain(empresa.RazonSocial);
        }
        else
        {
            cut.Find(".chip-filtro-quitar").Click();
            navegacion.Uri.Should().NotContain("contratadapor=");
            mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().ContratadaPorEmpresaId.Should().BeNull();
        }
    }

    private Task EncenderSeleccionMultiple(IRenderedComponent<Subcontratas> cut) =>
        cut.Find("button[aria-label='Selección múltiple']").ClickAsync(new MouseEventArgs());

    [Fact]
    public async Task Sin_identificacion_fiscal_muestra_error_y_no_envia()
    {
        var m = new MediatorFalso();
        var cut = Renderizar(m, url: "/subcontratas?accion=crear");
        await cut.InvokeAsync(() => cut.FindComponents<CampoTexto>().First(c => c.Instance.Placeholder != "CIF, DNI o NIE").Instance.ValorChanged.InvokeAsync("Empresa de prueba"));
        await cut.FindAll(".drawer-panel button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new MouseEventArgs());
        cut.Find("input[aria-required='true']").Should().NotBeNull();
        cut.FindAll(".campo-mensaje-error").Should().Contain(e => e.TextContent == "La identificación fiscal es obligatoria.");
        m.Enviadas.OfType<CrearSubcontrataCommand>().Should().BeEmpty();
    }

    /// <summary>
    /// Rediseño de listados, fase 1: cabecera de una línea con el contador, el ☑, el icono de
    /// «Exportar a Excel» y la primaria. Sin antetítulo ni rótulo de la empresa gestionada.
    /// </summary>
    [Fact]
    public void La_cabecera_es_de_una_linea_con_contador_seleccion_exportacion_y_primaria()
    {
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L."), Subcontrata("Pinturas Lauburu S.A.")] });

        var cabecera = cut.Find("header.cabecera-pagina");
        cabecera.QuerySelector(".cabecera-pagina-kicker").Should().BeNull("la maqueta no lleva antetítulo de grupo");
        cabecera.QuerySelector("h1")!.TextContent.Trim().Should().Be("Subcontratas");
        cabecera.QuerySelector(".cabecera-listado-contador")!.TextContent.Trim().Should().Be("2");
        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();

        var acciones = cabecera.QuerySelector(".acciones-cabecera")!;
        acciones.QuerySelectorAll("a[data-keytip=X]").Should().ContainSingle().Which.GetAttribute("aria-label").Should().Be("Exportar a Excel");
        acciones.QuerySelectorAll("button").Select(b => b.GetAttribute("aria-label") ?? b.TextContent.Trim())
            .Should().Equal("Selección múltiple", "Atajos de teclado", "Más acciones", "+ Nueva subcontrata");

        cut.FindAll("header.cabecera-pagina .menu-acciones").Should().ContainSingle();
        cut.Find("header.cabecera-pagina a[data-keytip=X]").GetAttribute("href").Should().Be("/subcontratas/exportar.xlsx");
    }

    [Fact]
    public void El_buscador_es_Filtrar_esta_pantalla_y_promete_razon_social_o_CIF()
    {
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] });

        var buscador = cut.Find(".barra-filtros-pastillas input[type=text]");
        buscador.GetAttribute("placeholder").Should().Be("Filtrar esta pantalla: razón social o CIF",
            "ObtenerSubcontratasQuery busca en los dos; los E2E usan este texto");
        buscador.GetAttribute("aria-label").Should().Be("Filtrar esta pantalla");
        buscador.HasAttribute("data-filtro-pantalla").Should().BeTrue("es lo que enfoca la tecla f (atajos-lista.js)");
    }

    /// <summary>
    /// La pastilla «Nivel» viaja en la consulta y en la URL, y su chip la nombra.
    /// El doble filtra por nivel: si la pantalla no lo enviara, se verían las dos.
    /// </summary>
    [Fact]
    public void La_pastilla_Nivel_de_servicio_filtra_la_consulta_y_la_url_y_su_chip_la_quita()
    {
        var mediador = new MediatorFalso
        {
            Subcontratas =
            [
                Subcontrata("Andamios Bidasoa S.L.", nivel: NivelServicioSubcontrata.Gestionada),
                Subcontrata("Pinturas Lauburu S.A.", nivel: NivelServicioSubcontrata.Supervisada),
            ]
        };
        var cut = Renderizar(mediador);
        var navegacion = Services.GetRequiredService<NavigationManager>();

        cut.FindAll(".barra-filtros-pastillas .menu-acciones-disparador-pastilla").Single(b => b.GetAttribute("aria-label") == "Nivel").Click();
        cut.FindAll(".barra-filtros-pastillas [role=menuitemradio]").Single(i => i.TextContent.Trim() == "Supervisada").Click();

        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().NivelServicio.Should().Be(NivelServicioSubcontrata.Supervisada);
        navegacion.Uri.Should().Contain("nivel=Supervisada");
        cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Select(b => b.TextContent.Trim()).Should().Equal("Pinturas Lauburu S.A.");
        cut.FindAll(".chip-filtro").Select(c => c.TextContent.Trim()).Should().Equal("Nivel: Supervisada");

        cut.Find(".chip-filtro-quitar").Click();

        navegacion.Uri.Should().NotContain("nivel=");
        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().NivelServicio.Should().BeNull();
        cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Should().HaveCount(2);
    }

    /// <summary>Un nivel que no existe en la URL no filtra (no es autoridad sobre lo que hay); uno válido sí.</summary>
    [Theory]
    [InlineData("subcontratas?nivel=Gestionada", NivelServicioSubcontrata.Gestionada)]
    [InlineData("subcontratas?nivel=Inventado", null)]
    public void El_nivel_de_la_url_solo_filtra_si_es_un_nivel_que_existe(string url, NivelServicioSubcontrata? esperado)
    {
        var mediador = new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] };
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => Seleccion);
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddScoped<IValidator<CrearSubcontrataCommand>>(_ => new InlineValidator<CrearSubcontrataCommand>());
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);

        Render<Subcontratas>();

        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().NivelServicio.Should().Be(esperado);
    }

    /// <summary>
    /// Filas con problema (decisión D-1): el tinte es el del estado de la Subcontrata, que es el de su documentación de
    /// Empresa, con el criterio del listado de Empresas: lo que bloquea el acceso (Vencido obligatorio o Pendiente) →
    /// peligro; por vencer o vencido que ningún Centro marca obligatorio → aviso; sin confirmar o al corriente → sin tinte.
    /// Los Trabajadores bloqueados de la Subcontrata no tiñen su fila.
    /// </summary>
    [Fact]
    public void Las_filas_se_tintan_por_el_estado_de_Empresa_de_la_Subcontrata_y_no_por_sus_Trabajadores()
    {
        var cut = Renderizar(new MediatorFalso
        {
            Subcontratas =
            [
                Subcontrata("A Vencida S.L.", estado: EstadoDocumento.Vencido),
                Subcontrata("A2 Pendiente S.L.", estado: EstadoDocumento.Faltante, faltantes: ["Seguro RC"]),
                Subcontrata("A3 Vencida sin bloqueo S.L.", estado: EstadoDocumento.Vencido, vencidoSinBloqueo: true),
                Subcontrata("B Urgente S.L.", estado: EstadoDocumento.Urgente),
                Subcontrata("C Proxima S.L.", estado: EstadoDocumento.Proximo),
                Subcontrata("D Trabajadores bloqueados S.L.", vencidas: [Incidencia("Aptitud médica", EstadoDocumento.Vencido)],
                    trabajadoresBloqueados: 3),
                Subcontrata("E Al corriente S.L."),
            ]
        });

        string Tinte(string nombre)
        {
            var clases = cut.FindAll(".tarjeta-fila-acordeon").Single(f => f.TextContent.Contains(nombre)).ClassList;
            return clases.Contains("fila-tintada-peligro") ? "peligro" : clases.Contains("fila-tintada-aviso") ? "aviso" : "ninguno";
        }

        Tinte("A Vencida").Should().Be("peligro");
        Tinte("A2 Pendiente").Should().Be("peligro");
        Tinte("A3 Vencida sin bloqueo").Should().Be("aviso", "un vencido que ningún Centro marca obligatorio solo avisa");
        Tinte("B Urgente").Should().Be("aviso");
        Tinte("C Proxima").Should().Be("aviso", "«Por vencer» tiñe de ámbar en la maqueta, urgente o no");
        Tinte("D Trabajadores bloqueados").Should().Be("ninguno", "sus Trabajadores bloqueados son un recuento aparte (D-1)");
        Tinte("E Al corriente").Should().Be("ninguno");
    }

    /// <summary>Todo arranca contraído; «Expandir todo» vive en la fila de los filtros y solo abre las filas con documentos pendientes.</summary>
    [Fact]
    public void Todo_arranca_contraido_y_Expandir_todo_vive_en_la_barra_de_filtros()
    {
        var cut = Renderizar(new MediatorFalso
        {
            Subcontratas =
            [
                Subcontrata("Andamios Bidasoa S.L.", vencidas: [Incidencia("Aptitud médica — Sonia Cano", EstadoDocumento.Vencido)]),
                Subcontrata("Pinturas Lauburu S.A.", proximas: [Incidencia("EPIs — Ane Etxeberria", EstadoDocumento.Urgente)]),
                Subcontrata("Transportes Argia S.A."),
            ]
        });
        cut.FindAll(".boton-expandir-fila").Select(b => b.GetAttribute("aria-expanded")).Should().Equal("false", "false");

        var boton = cut.FindAll(".barra-herramientas-lista button").Single(b => b.TextContent.Contains("todo", StringComparison.Ordinal));
        boton.TextContent.Trim().Should().Be("Expandir todo");
        boton.Click();

        cut.FindAll(".boton-expandir-fila").Select(b => b.GetAttribute("aria-expanded")).Should().Equal("true", "true");
        cut.FindAll(".barra-herramientas-lista button").Select(b => b.TextContent.Trim()).Should().Contain("Contraer todo");
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    public void El_pie_siempre_aparece_y_la_navegacion_solo_con_mas_de_una_pagina(int subcontratas, bool conPaginador)
    {
        var cut = Renderizar(new MediatorFalso
        {
            Subcontratas = Enumerable.Range(1, subcontratas).Select(i => Subcontrata($"Subcontrata {i:00}")).ToList()
        });

        cut.Find(".paginador-pie-listado .paginador-texto").TextContent.Trim().Should().EndWith($"Mostrando 20 de {subcontratas}");
        (cut.FindAll(".paginador-inicio button").Count > 0).Should().Be(conPaginador, "la navegación solo existe con más de una página");
        cut.Find(".paginador-opciones-tamano").Should().NotBeNull();
        var tarjeta = cut.Find(".tarjeta-listado");
        tarjeta.QuerySelector(".tarjeta-listado-contenido .marco-lista-subcontratas").Should().NotBeNull();
        cut.Find(".paginador-pie-listado .leyenda-atajos-lista").Should().NotBeNull();
    }

    /// <summary>
    /// Cabecera de columnas y fila comparten la misma rejilla: si no llevan el
    /// mismo número de celdas, las columnas no cuadran — y con selección
    /// múltiple entra una casilla más en las dos.
    /// </summary>
    [Fact]
    public void La_cabecera_de_columnas_y_la_fila_tienen_el_mismo_numero_de_celdas()
    {
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] });

        var cabecera = cut.Find(".cabecera-columnas-subcontratas");
        cabecera.Children.Select(c => c.TextContent.Trim()).Where(t => t.Length > 0)
            .Should().Equal(["Subcontrata", "Contratada por", "Nivel", "Cumplimiento", "Estado documental"],
                "«Vencidos» y «Por vencer» ya no son columnas: sus cifras son el motivo bajo la pastilla de estado");
        cut.Find(".tarjeta-fila-acordeon-cabecera").Children.Length.Should().Be(cabecera.Children.Length,
            "sin selección múltiple");

        cut.Find("button[aria-label='Selección múltiple']").Click();

        cut.Find(".tarjeta-fila-acordeon-cabecera").Children.Length
            .Should().Be(cut.Find(".cabecera-columnas-subcontratas").Children.Length,
                "con selección múltiple la casilla entra en la fila y su hueco en la cabecera");
    }

    /// <summary>
    /// La pastilla de estado se pinta SIEMPRE, también con vencidos (en Centros llegó a faltar justo ahí,
    /// auditoría del 2026-10-09 § 12.2), y debajo va el motivo (decisión D-1): primero lo que explica el estado de la
    /// Subcontrata (sus documentos de Empresa y los Tipos obligatorios que le faltan, el mismo texto que el listado de
    /// Empresas) y después, aparte, cuántos de sus Trabajadores están bloqueados en algún Centro.
    /// </summary>
    [Fact]
    public void Cada_fila_dice_su_estado_de_Empresa_y_debajo_el_motivo_con_los_Trabajadores_bloqueados_aparte()
    {
        var hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();
        var vencidoDeEmpresa = DeEmpresa("Seguro RC", EstadoDocumento.Vencido, hoy.AddDays(-3));
        var cut = Renderizar(new MediatorFalso
        {
            Subcontratas =
            [
                Subcontrata("Andamios Bidasoa S.L.", estado: EstadoDocumento.Vencido, incidenciasDeEmpresa: [vencidoDeEmpresa],
                    vencidas: [Incidencia("Formación PRL — Iñaki Otaegi", EstadoDocumento.Vencido)], trabajadoresBloqueados: 2),
                Subcontrata("Transportes Argia S.A."),
                Subcontrata("Electricidad Zubia S.L.", estado: EstadoDocumento.Faltante, faltantes: ["Certificado TGSS"]),
                Subcontrata("Grúas Urola S.L.", vencidas: [Incidencia("EPIs — Ane Etxeberria", EstadoDocumento.Vencido)], trabajadoresBloqueados: 1),
            ]
        });

        var celdas = cut.FindAll(".tarjeta-fila-acordeon-cabecera .celda-estado-subcontrata");
        celdas.Should().HaveCount(4);
        celdas.Should().OnlyContain(c => c.QuerySelectorAll(".estado-fila").Length == 1, "una celda de estado por fila, y un solo estado en ella");

        string Estado(int fila) =>
            (celdas[fila].QuerySelector(".estado-fila > .badge") ?? celdas[fila].QuerySelector("[data-pieza=estado-correcto]"))!.TextContent.Trim();
        string? Motivo(int fila) => celdas[fila].QuerySelector(".estado-fila-motivo")?.TextContent.Trim();

        Estado(0).Should().Be("Vencido");
        Motivo(0).Should().Be(MotivoIncidenciasUi.Texto([vencidoDeEmpresa], hoy) + " · 2 Trabajadores bloqueados en algún Centro");
        Estado(1).Should().Be("Sin incidencias");
        celdas[1].QuerySelector(".estado-fila > .badge").Should().BeNull("lo correcto no lleva pastilla de color");
        celdas[1].QuerySelector(".estado-fila-motivo").Should().BeNull("sin nada pendiente no hay motivo que dar");
        Estado(2).Should().Be("Pendiente");
        Motivo(2).Should().Be(MotivoIncidenciasUi.Texto([], ["Certificado TGSS"], hoy));
        Estado(3).Should().Be("Sin incidencias", "un Trabajador bloqueado no cambia el estado de la Subcontrata (D-1)");
        Motivo(3).Should().Be("1 Trabajador bloqueado en algún Centro");
        cut.FindAll(".celda-sin-recuento").Should().BeEmpty("ya no hay columnas de recuento que reservar con un guion");
    }

    /// <summary>
    /// La franja de estado filtra la consulta y la URL (varios estados a la vez, separados por coma), dice
    /// cuántas filas hay en cada estado sin contar el propio filtro de estado, y «Todas» lo quita.
    /// </summary>
    [Fact]
    public void La_franja_de_estado_filtra_la_consulta_y_la_url_y_cuenta_por_estado()
    {
        var mediador = new MediatorFalso
        {
            Subcontratas =
            [
                Subcontrata("Andamios Bidasoa S.L.", estado: EstadoDocumento.Vencido),
                Subcontrata("Grúas Urola S.L.", estado: EstadoDocumento.Urgente),
                Subcontrata("Pinturas Lauburu S.A.", estado: EstadoDocumento.SinConfirmar),
                Subcontrata("Transportes Argia S.A."),
            ]
        };
        var cut = Renderizar(mediador);
        var navegacion = Services.GetRequiredService<NavigationManager>();

        // El texto del botón es la cifra pegada al rótulo: la separación es de estilo, no de texto.
        IReadOnlyList<string> Botones() => cut.FindAll(".franja-estado .franja-estado-boton")
            .Select(b => System.Text.RegularExpressions.Regex.Replace(b.TextContent, @"\s+", " ").Trim()).ToList();
        IReadOnlyList<string> Filas() => cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Select(b => b.TextContent.Trim()).ToList();

        Botones().Should().Equal("Todos4", "1Vencidos", "0Pendiente", "0Vencido · en tolerancia", "1Por vencer", "1Sin confirmar", "1Sin incidencias");
        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().ConRecuentosPorEstado.Should().BeTrue();

        cut.Find(".franja-estado [data-estado='Vencido']").Click();

        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().EstadoDocumental.Should().Be("Vencido");
        navegacion.Uri.Should().Contain("estado=Vencido");
        Filas().Should().Equal("Andamios Bidasoa S.L.");
        Botones().Should().Equal(["Todos4", "1Vencidos", "0Pendiente", "0Vencido · en tolerancia", "1Por vencer", "1Sin confirmar", "1Sin incidencias"],
            "los recuentos no cuentan el propio filtro de estado: si no, al filtrar los demás botones dirían cero");

        cut.Find(".franja-estado [data-estado='SinConfirmar']").Click();

        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().EstadoDocumental.Should().Be("Vencido,SinConfirmar");
        Filas().Should().Equal("Andamios Bidasoa S.L.", "Pinturas Lauburu S.A.");

        cut.FindAll(".franja-estado .franja-estado-boton")[0].Click();

        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().EstadoDocumental.Should().BeNull();
        navegacion.Uri.Should().NotContain("estado=");
        Filas().Should().HaveCount(4);
    }

    /// <summary>
    /// El estado de la URL es una coordenada que viene de fuera: solo filtra con estados que la franja ofrece.
    /// </summary>
    [Theory]
    [InlineData("subcontratas?estado=Urgente,Proximo", "Urgente,Proximo")]
    [InlineData("subcontratas?estado=Vencido,Inventado", "Vencido")]
    [InlineData("subcontratas?estado=Inventado", null)]
    public void El_estado_de_la_url_solo_filtra_con_estados_que_existen(string url, string? esperado)
    {
        var mediador = new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] };
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => Seleccion);
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddScoped<IValidator<CrearSubcontrataCommand>>(_ => new InlineValidator<CrearSubcontrataCommand>());
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);

        Render<Subcontratas>();

        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().EstadoDocumental.Should().Be(esperado);
    }

    /// <summary>
    /// «Quitar filtros» del vacío por filtro limpia también el estado, en memoria y en la URL: si quedara en
    /// la URL, la siguiente pasada de parámetros lo repondría.
    /// </summary>
    [Fact]
    public void Quitar_filtros_limpia_tambien_el_estado_de_la_url()
    {
        var mediador = new MediatorFalso { Subcontratas = [Subcontrata("Transportes Argia S.A.")] };
        var cut = Renderizar(mediador);
        var navegacion = Services.GetRequiredService<NavigationManager>();

        cut.Find(".franja-estado [data-estado='Vencido']").Click();
        cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Should().BeEmpty();
        navegacion.Uri.Should().Contain("estado=Vencido");

        cut.FindAll(".estado-vacio button").Single(b => b.TextContent.Trim() == "Quitar los filtros").Click();

        navegacion.Uri.Should().NotContain("estado=");
        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().EstadoDocumental.Should().BeNull();
        cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Should().HaveCount(1);
    }

    /// <summary>La lista es una sola tarjeta: cabecera de columnas y filas dentro del mismo marco.</summary>
    [Fact]
    public void La_cabecera_de_columnas_y_las_filas_viven_en_el_mismo_marco()
    {
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] });

        var marco = cut.Find(".marco-lista-subcontratas");
        marco.Children.Select(c => c.ClassName!.Split(' ')[0]).Should().Equal("cabecera-columnas-subcontratas", "lista-filas-acordeon");
    }

    /// <summary>
    /// <c>CumplimientoPorcentaje</c> es <c>null</c> cuando ningún trabajador
    /// tiene un documento exigido por un centro activo. Antes el nombre
    /// accesible interpolaba el valor sin mirarlo y anunciaba «% de
    /// cumplimiento…»: un número que no existe.
    /// </summary>
    [Fact]
    public void Sin_universo_de_requisitos_la_barra_no_se_anuncia_como_un_porcentaje()
    {
        var cut = Renderizar(new MediatorFalso
        {
            Subcontratas = [Subcontrata("Limpiezas Goiko S.L.U.", cumplimiento: null), Subcontrata("Soldaduras Iparra S. Coop.", cumplimiento: 84)]
        });

        cut.Find(".barra-cumplimiento-sin-universo").GetAttribute("aria-label").Should()
            .Be("Sin trabajadores con documentos exigidos por algún centro activo");
        cut.Markup.Should().Contain("84% de cumplimiento", "con universo la barra sigue diciendo su porcentaje");
        cut.FindAll(".tarjeta-fila-acordeon-cabecera [data-pieza=anillo]")
            .Should().BeEmpty("en los listados el cumplimiento es barra con cifra, no anillo");
        cut.FindAll(".tarjeta-fila-acordeon-cabecera [data-pieza=barra-cumplimiento]").Should().HaveCount(2);
    }

    /// <summary>
    /// El mockup explicaba el nivel como «TALVEG gestiona / vigila su
    /// documentación», y eso hace de la plataforma un Operador CAE. Quien
    /// gestiona es la organización que opera el tenant.
    /// </summary>
    [Fact]
    public void El_nivel_de_servicio_se_explica_sin_atribuir_la_gestion_a_TALVEG()
    {
        var cut = Renderizar(new MediatorFalso
        {
            Subcontratas = [Subcontrata("Electricidad Zubia S.L.", nivel: NivelServicioSubcontrata.Supervisada)]
        });

        var nivel = cut.Find(".tarjeta-fila-acordeon-cabecera .celda-nivel-subcontrata");
        nivel.TextContent.Trim().Should().Be("Supervisada");
        var explicacion = nivel.GetAttribute("title");

        explicacion.Should().Contain("solo se audita su cumplimiento", "es lo que distingue Supervisada de Gestionada");
        explicacion.Should().NotContain("TALVEG");
    }

    /// <summary>
    /// Patrón de listados sin menú «⋯» (2026-10-08): un clic en la fila abre la vista rápida
    /// —el panel del Context Workspace, no la vista previa antigua— y a la página Subcontrata
    /// 360 se va con el icono 360 del final de la fila, que es un enlace real.
    /// </summary>
    [Fact]
    public async Task El_clic_en_la_fila_abre_la_vista_rapida_y_el_icono_360_enlaza_a_la_pagina()
    {
        var id = Guid.NewGuid();
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.", id: id)] });

        cut.FindAll(".lista-filas-acordeon .menu-acciones-disparador").Should().BeEmpty("la fila no lleva menú «⋯»");
        cut.Find(".lista-filas-acordeon a.boton-360-pagina").GetAttribute("href").Should().Be($"/subcontratas/{id}");

        await cut.Find(".fila-pulsable").ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual
            .Should().Be(new WorkspaceFrame(EntidadWorkspace.Subcontrata, id, "Andamios Bidasoa S.L.", "informacion"));
        cut.FindAll("aside.drawer-preview-subcontrata").Should().BeEmpty("la vista previa antigua ya no existe");
        cut.Find(".tarjeta-fila-acordeon").ClassList.Should().Contain("fila-en-vista-previa", "la fila del panel abierto queda marcada");
    }

    /// <summary>
    /// El nombre es el destino de teclado del clic en la fila (la fila entera no se alcanza
    /// con Tab): un botón con nombre accesible propio, no un enlace a la página.
    /// </summary>
    [Fact]
    public async Task El_nombre_de_la_fila_es_un_boton_que_abre_la_vista_rapida()
    {
        var id = Guid.NewGuid();
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.", id: id)] });

        var nombre = cut.Find(".celda-identidad-subcontrata .enlace-nombre-fila");
        nombre.TagName.Should().Be("BUTTON");
        nombre.ClassList.Should().Contain("nombre-abre-vista-rapida");
        nombre.GetAttribute("aria-label").Should().Be("Abrir la vista rápida de Andamios Bidasoa S.L.");

        await nombre.ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual
            .Should().Be(new WorkspaceFrame(EntidadWorkspace.Subcontrata, id, "Andamios Bidasoa S.L.", "informacion"));
    }

    /// <summary>
    /// Los controles de dentro de la fila hacen lo suyo y no dejan subir el clic: copiar el
    /// CIF no abre además la vista rápida.
    /// <para>
    /// El desplegable NO se prueba aquí: su manejador repinta la lista, bUnit pierde entonces
    /// el manejador de la fila y el test quedaría en verde aunque se quitara el corte (medido
    /// por mutación en Empresas, 2026-10-09). Esa propiedad la prueba
    /// <c>SubcontratasFilaSinMenuE2ETests</c> en un navegador real.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Copiar_el_cif_no_abre_la_vista_rapida()
    {
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] });

        await cut.Find(".lista-filas-acordeon .boton-copiar-en-linea").ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual
            .Should().BeNull("el clic se queda en el control; solo el resto de la fila abre el panel");
    }

    /// <summary>
    /// La casilla (que reacciona al cambio, no al clic) y el icono 360 (que navega el
    /// navegador) no tienen manejador de clic propio y cortan la subida: bUnit lo dice con
    /// «nadie recibe este clic». Sin el corte, el clic llegaría a la fila —que sí lo
    /// atiende— y no habría excepción.
    /// </summary>
    [Theory]
    [InlineData("input[aria-label='Seleccionar la empresa Andamios Bidasoa S.L.']")]

    public async Task La_casilla_y_el_icono_360_cortan_el_clic_antes_de_la_fila(string selector)
    {
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] });
        await EncenderSeleccionMultiple(cut);

        var clic = () => cut.Find(".lista-filas-acordeon " + selector).ClickAsync(new MouseEventArgs());

        await clic.Should().ThrowAsync<MissingEventHandlerException>();
        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().BeNull();
    }

    /// <summary>El CIF se copia con un clic desde la fila, con nombre accesible que dice qué copia.</summary>
    [Fact]
    public void El_cif_de_la_fila_es_copiable_y_una_subcontrata_sin_cif_no_ofrece_copiar_nada()
    {
        var conCif = Subcontrata("Andamios Bidasoa S.L.");
        var sinCif = Subcontrata("Pinturas Lauburu S.A.") with { Cif = null };
        var cut = Renderizar(new MediatorFalso { Subcontratas = [conCif, sinCif] });

        var copiables = cut.FindAll(".lista-filas-acordeon .boton-copiar-en-linea");
        copiables.Should().ContainSingle("solo hay un CIF que copiar");
        copiables[0].TextContent.Trim().Should().Be(conCif.Cif);
        copiables[0].GetAttribute("aria-label").Should().Be($"Copiar el CIF {conCif.Cif}");
    }

    /// <summary>
    /// La baja solo vive en la selección múltiple (patrón de listados sin menú «⋯»): la fila no
    /// la ofrece. Pide confirmación y manda el lote con ESA fila, no el comando individual.
    /// </summary>
    [Fact]
    public async Task Eliminar_solo_esta_en_la_seleccion_multiple_pide_confirmacion_y_manda_esa_fila()
    {
        var id = Guid.NewGuid();
        var mediador = new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.", id: id), Subcontrata("Pinturas Lauburu S.A.")] };
        var cut = Renderizar(mediador);

        cut.FindAll(".lista-filas-acordeon button").Select(b => b.TextContent.Trim())
            .Should().NotContain("Eliminar", "la fila no ofrece la baja");

        await EncenderSeleccionMultiple(cut);
        await cut.Find("input[aria-label='Seleccionar la empresa Andamios Bidasoa S.L.']").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Eliminar seleccionados")
            .ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=dialog]").Should().NotBeEmpty("el diálogo de confirmación es la barrera");
        mediador.Enviadas.OfType<EliminarSubcontratasCommand>().Should().BeEmpty("pulsar «Eliminar seleccionados» no puede borrar sin confirmar");

        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EliminarSubcontratasCommand>().Single().Ids.Should().Equal([id], "se elimina la fila marcada, y solo esa");
    }

    /// <summary>En lote, un único «Deshacer» para todo el lote, y restaura solo las que el lote sí eliminó.</summary>
    [Fact]
    public async Task Eliminar_en_lote_ofrece_un_unico_Deshacer_que_restaura_las_que_cayeron()
    {
        var elegida = Guid.NewGuid();
        var mediador = new MediatorFalso
        {
            LoteDevuelveIds = true,
            Subcontratas = [Subcontrata("Andamios Bidasoa S.L.", id: elegida), Subcontrata("Pinturas Lauburu S.A.")]
        };
        var cut = Renderizar(mediador);

        cut.Find("button[aria-label='Selección múltiple']").Click();
        await cut.Find("input[aria-label='Seleccionar la empresa Andamios Bidasoa S.L.']")
            .ChangeAsync(new ChangeEventArgs { Value = true });
        cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Eliminar seleccionados").Click();
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar").Click();

        var avisos = Services.GetRequiredService<ToastService>();
        var aviso = avisos.Mensajes.Single(m => m.TextoAccion == "Deshacer");

        await cut.InvokeAsync(() => avisos.EjecutarAccionAsync(aviso.Id));

        mediador.Enviadas.OfType<RestaurarSubcontrataCommand>().Select(c => c.Id).Should().Equal([elegida]);
    }

    /// <summary>
    /// La búsqueda vuelve por <c>OnParametersSet</c> desde <c>?q=</c>: quitarla
    /// solo en memoria dejaría la URL con el filtro, y la siguiente pasada de
    /// parámetros (recargar, compartir el enlace, volver atrás) lo repondría.
    /// </summary>
    [Fact]
    public void Quitar_la_busqueda_desde_el_chip_la_quita_tambien_de_la_url()
    {
        var mediador = new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] };
        var cut = Renderizar(mediador, busqueda: "Bidasoa");
        var navegacion = Services.GetRequiredService<NavigationManager>();

        cut.Find(".chip-filtro").TextContent.Should().Contain("Bidasoa", "el filtro activo se ve");
        navegacion.Uri.Should().Contain("q=Bidasoa", "es el punto de partida de este caso");

        cut.Find(".chip-filtro-quitar").Click();

        navegacion.Uri.Should().NotContain("q=");
        cut.FindAll(".chip-filtro").Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().Busqueda.Should().BeNull();
    }

    [Fact]
    public void Quitar_la_busqueda_desde_el_estado_vacio_la_quita_tambien_de_la_url()
    {
        var cut = Renderizar(new MediatorFalso(), busqueda: "Nervión");
        var navegacion = Services.GetRequiredService<NavigationManager>();
        cut.Markup.Should().Contain("Ninguna subcontrata con estos filtros", "es el punto de partida de este caso");

        cut.Find(".estado-vacio button").Click();

        navegacion.Uri.Should().NotContain("q=");
    }

    [Fact]
    public async Task Enter_sobre_la_fila_enfocada_abre_la_vista_rapida_como_el_clic()
    {
        var id = Guid.NewGuid();
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.", id: id)] });
        var atajos = cut.FindComponent<AtajosListaTeclado>().Instance;

        await cut.InvokeAsync(() => atajos.RecibirAtajo("j"));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("Enter"));

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual
            .Should().Be(new WorkspaceFrame(EntidadWorkspace.Subcontrata, id, "Andamios Bidasoa S.L.", "informacion"));
    }

    /// <summary>
    /// Tecla «x»: marcar una fila enciende la selección múltiple. Una fila marcada sin casilla
    /// a la vista sería selección invisible justo antes de «Eliminar seleccionados».
    /// </summary>
    [Fact]
    public async Task La_tecla_x_enciende_la_seleccion_multiple_y_marca_la_fila_enfocada()
    {
        const string casilla = "input[aria-label='Seleccionar la empresa Andamios Bidasoa S.L.']";
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] });
        cut.FindAll(casilla).Should().BeEmpty("punto de partida: sin casillas");

        var atajos = cut.FindComponent<AtajosListaTeclado>().Instance;
        await cut.InvokeAsync(() => atajos.RecibirAtajo("j"));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("x"));

        cut.Find(casilla).HasAttribute("checked").Should().BeTrue();
        cut.FindAll(".barra-acciones-lote button").Select(b => b.TextContent.Trim()).Should().Contain("Eliminar seleccionados");
    }

    /// <summary>
    /// Tecla «e»: la vista rápida de la fila enfocada, ya en edición. La petición queda en el
    /// servicio para que el panel la atienda (y solo para esa ficha).
    /// </summary>
    [Fact]
    public async Task La_tecla_e_abre_la_vista_rapida_de_la_fila_enfocada_pidiendo_edicion()
    {
        var id = Guid.NewGuid();
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.", id: id)] });
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        var atajos = cut.FindComponent<AtajosListaTeclado>().Instance;

        await cut.InvokeAsync(() => atajos.RecibirAtajo("e"));
        workspace.FrameActual.Should().BeNull("sin fila enfocada ni panel abierto, «e» no tiene qué editar");

        await cut.InvokeAsync(() => atajos.RecibirAtajo("j"));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("e"));

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Subcontrata, id, "Andamios Bidasoa S.L.", "informacion"));
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Subcontrata, id).Should().BeTrue("la edición quedó pedida para esa ficha");
    }

    /// <summary>
    /// Sin fila enfocada, «e» edita la ficha que esté abierta, aunque su Subcontrata no esté en
    /// la página (el filtro la dejó fuera o la lista está vacía): el nombre sale del frame abierto.
    /// </summary>
    [Fact]
    public async Task La_tecla_e_sin_fila_enfocada_edita_la_ficha_abierta_aunque_no_este_en_la_lista()
    {
        var fueraDeLaLista = Guid.NewGuid();
        var cut = Renderizar(new MediatorFalso());
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Subcontrata, fueraDeLaLista, "Pinturas Lauburu S.A.", "supervision"));

        await cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo("e"));

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Subcontrata, fueraDeLaLista, "Pinturas Lauburu S.A.", "informacion"));
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Subcontrata, fueraDeLaLista).Should().BeTrue();
    }

    /// <summary>
    /// El Workspace no es modal: con la ficha de la subcontrata abierta, la baja se confirma
    /// desde la lista que queda detrás, y es la lista quien retira la ficha. Solo se retira si
    /// su subcontrata iba en el lote.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Eliminar_en_lote_retira_la_ficha_abierta_solo_si_su_subcontrata_iba_en_el_lote(bool ibaEnElLote)
    {
        var elegida = Guid.NewGuid();
        var otra = Guid.NewGuid();
        var mediador = new MediatorFalso
        {
            Subcontratas = [Subcontrata("Andamios Bidasoa S.L.", id: elegida), Subcontrata("Pinturas Lauburu S.A.", id: otra)]
        };
        var cut = Renderizar(mediador);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => workspace.AbrirAsync(
            EntidadWorkspace.Subcontrata, ibaEnElLote ? elegida : otra, "Ficha abierta", "informacion"));
        workspace.EstaAbierto.Should().BeTrue("control positivo: la ficha estaba abierta");

        cut.Find("button[aria-label='Selección múltiple']").Click();
        await cut.Find("input[aria-label='Seleccionar la empresa Andamios Bidasoa S.L.']")
            .ChangeAsync(new ChangeEventArgs { Value = true });
        cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Eliminar seleccionados").Click();
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar").Click();

        mediador.Enviadas.OfType<EliminarSubcontratasCommand>().Single().Ids.Should().Equal([elegida],
            "el caso solo vale si el lote pidió esa subcontrata y ninguna otra");
        workspace.EstaAbierto.Should().Be(!ibaEnElLote);
    }

    /// <summary>La guarda de la retirada: un lote que no eliminó NADA no toca la ficha abierta de una subcontrata que iba en él.</summary>
    [Fact]
    public async Task Un_lote_que_no_elimina_nada_no_retira_la_ficha_abierta()
    {
        var elegida = Guid.NewGuid();
        var mediador = new MediatorFalso
        {
            Subcontratas = [Subcontrata("Andamios Bidasoa S.L.", id: elegida), Subcontrata("Pinturas Lauburu S.A.")],
            EliminadosForzados = 0
        };
        var cut = Renderizar(mediador);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Subcontrata, elegida, "Andamios Bidasoa S.L.", "informacion"));

        cut.Find("button[aria-label='Selección múltiple']").Click();
        await cut.Find("input[aria-label='Seleccionar la empresa Andamios Bidasoa S.L.']").ChangeAsync(new ChangeEventArgs { Value = true });
        cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Eliminar seleccionados").Click();
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar").Click();

        mediador.Enviadas.OfType<EliminarSubcontratasCommand>().Single().Ids.Should().Equal([elegida], "el caso solo vale si el lote pidió esa subcontrata");
        workspace.EstaAbierto.Should().BeTrue("no cayó nada: no hay nada muerto que retirar");
    }

    [Fact]
    public async Task Consulta_puede_marcar_filas_pero_no_se_le_ofrece_eliminar_las_seleccionadas()
    {
        // EliminarSubcontratasCommand es ICommand que AutorizacionEscrituraBehavior deniega a
        // Consulta. El ☑ «Selección múltiple» de la cabecera sigue (seleccionar es lectura),
        // así que se marca una fila para que la barra de lote tuviera motivo para salir.
        this.ConRolDeEscritura(Roles.Consulta);
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] });

        cut.Find("button[aria-label='Selección múltiple']").Click();
        await cut.Find("input[aria-label='Seleccionar la empresa Andamios Bidasoa S.L.']").ChangeAsync(new ChangeEventArgs { Value = true });

        cut.Markup.Should().Contain("Andamios Bidasoa S.L.", "la lista es lectura: la fila se ve");
        cut.FindAll(".barra-acciones-lote").Should().BeEmpty();
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Eliminar seleccionados");
    }

    // --- Empresa gestionada activa (lote 3 del selector de Tenant beneficiario) ----------------

    private static readonly Guid Origen = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid EmpresaNorte = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid EmpresaSur = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");

    private static MediatorFalso ConCartera(bool origenGestionado)
    {
        var mediador = new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] };
        mediador.Autorizados.Clear();
        mediador.Autorizados.AddRange(
        [
            new ClienteAutorizadoDto(Origen, "Operador de prueba", EsOrigen: true, EsGestionadoPorOperacion: origenGestionado),
            new ClienteAutorizadoDto(EmpresaNorte, "Empresa Norte", EsOrigen: false, EsGestionadoPorOperacion: true),
            new ClienteAutorizadoDto(EmpresaSur, "Empresa Sur", EsOrigen: false, EsGestionadoPorOperacion: true),
        ]);
        return mediador;
    }

    /// <summary>
    /// Un filtro guardado define la vista entera, también el estado documental: el que trae se aplica
    /// (validado como el de la URL) y, si no trae ninguno, el de la franja se quita.
    /// </summary>
    [Fact]
    public async Task Un_filtro_guardado_aplica_su_estado_y_quita_el_que_no_trae()
    {
        Subcontratas.ParametrosDeVista.Should().Contain("estado", "si no, «Guardar filtro» no lo recordaría");
        var mediador = new MediatorFalso
        {
            Subcontratas =
            [
                Subcontrata("Andamios Bidasoa S.L.", estado: EstadoDocumento.Vencido),
                Subcontrata("Transportes Argia S.A."),
            ]
        };
        var cut = Renderizar(mediador);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var guardados = cut.FindComponent<FiltrosGuardadosDeListado>().Instance;

        await cut.InvokeAsync(() => guardados.OnAplicar.InvokeAsync(new Dictionary<string, string?> { ["estado"] = "Vencido,Inventado" }));

        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().EstadoDocumental.Should().Be("Vencido");
        navegacion.Uri.Should().Contain("estado=Vencido").And.NotContain("Inventado");
        cut.WaitForAssertion(() => cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Should().ContainSingle());

        await cut.InvokeAsync(() => guardados.OnAplicar.InvokeAsync(new Dictionary<string, string?> { ["q"] = "Argia" }));

        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().EstadoDocumental.Should().BeNull("la vista guardada no trae estado");
        navegacion.Uri.Should().NotContain("estado=").And.Contain("q=Argia");
    }

    private static int ConsultasDeLista(MediatorFalso mediador) => mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Count();

    /// <summary>
    /// Rediseño de listados, fase 1: la cabecera de una línea ya no repite qué empresa
    /// gestionada está activa —lo dice el selector de la barra lateral—, pero la lista sí es la
    /// de esa empresa.
    /// </summary>
    [Fact]
    public void Con_varias_empresas_gestionadas_la_lista_es_la_de_la_activa_sin_rotulo_en_la_cabecera()
    {
        Seleccion = new SeleccionEmpresaGestionadaDePrueba(EmpresaSur);

        var cut = Renderizar(ConCartera(origenGestionado: false));

        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();
        cut.Find(".cabecera-pagina .cabecera-listado-contador").TextContent.Trim().Should().Be("1");
        cut.Markup.Should().Contain("Andamios Bidasoa S.L.");
    }

    [Fact]
    public void Un_usuario_mono_Tenant_no_ve_cabecera_de_empresa_gestionada()
    {
        var cut = Renderizar(new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.")] });

        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();
        cut.Markup.Should().Contain("Andamios Bidasoa S.L.", "la lista se pinta como siempre");
    }

    [Fact]
    public void Sin_empresa_elegida_y_con_el_origen_sin_gestionar_pide_elegir_y_no_muestra_datos_del_origen()
    {
        var mediador = ConCartera(origenGestionado: false);

        var cut = Renderizar(mediador);

        cut.Markup.Should().Contain("Selecciona una empresa de tu cartera");
        cut.Markup.Should().NotContain("Andamios Bidasoa S.L.");
        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty("no hay empresa activa que nombrar en el estado 4a");
        cut.FindAll("header.cabecera-pagina a[data-keytip=X]").Should().BeEmpty("el icono exportaría datos del origen sin Empresa elegida");
        cut.FindAll(".cabecera-pagina .cabecera-listado-contador").Should().BeEmpty();
        ConsultasDeLista(mediador).Should().Be(0, "no se piden las subcontratas de la organización de origen");
    }

    [Fact]
    public void Con_el_origen_gestionado_y_sin_empresa_elegida_la_lista_es_la_del_origen()
    {
        var cut = Renderizar(ConCartera(origenGestionado: true));

        cut.Markup.Should().NotContain("Selecciona una empresa de tu cartera");
        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();
        cut.Markup.Should().Contain("Andamios Bidasoa S.L.");
    }

    [Fact]
    public void Mientras_se_resuelve_la_empresa_activa_no_se_monta_la_lista_ni_se_ofrece_la_exportacion()
    {
        var mediador = ConCartera(origenGestionado: false);
        var puerta = new TaskCompletionSource();
        mediador.RetenerAutorizados = puerta.Task;

        var cut = Renderizar(mediador);
        cut.FindAll("header.cabecera-pagina a[data-keytip=X]").Should().BeEmpty("sin Empresa resuelta no se ofrece el enlace Exportar");
        ConsultasDeLista(mediador).Should().Be(0);

        puerta.SetResult();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Selecciona una empresa de tu cartera"));
        cut.FindAll("header.cabecera-pagina a[data-keytip=X]").Should().BeEmpty();
        ConsultasDeLista(mediador).Should().Be(0, "ni antes ni después de resolverse se pide la lista del origen");
    }

    [Fact]
    public void Con_el_contexto_resuelto_a_una_empresa_la_lista_se_monta_tras_la_carga()
    {
        Seleccion = new SeleccionEmpresaGestionadaDePrueba(EmpresaSur);
        var mediador = ConCartera(origenGestionado: false);
        var puerta = new TaskCompletionSource();
        mediador.RetenerAutorizados = puerta.Task;

        var cut = Renderizar(mediador);
        ConsultasDeLista(mediador).Should().Be(0);
        cut.Markup.Should().NotContain("Andamios Bidasoa S.L.");

        puerta.SetResult();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Andamios Bidasoa S.L."));
    }

    /// <summary>
    /// S12 (lote 2a): el alta usa el kit DrawerFormulario, que pregunta al «Cancelar» como la X (D-05); la salida por navegación la fijan las pruebas de aviso de la pantalla.
    /// Esta prueba fija que la pantalla le pasa su «hay cambios» y su estado: sin cambios cierra, con la razón social
    /// escrita pregunta.
    /// </summary>
    [Fact]
    public async Task El_alta_pregunta_al_cancelar_con_datos_escritos_y_sin_cambios_cierra()
    {
        var cut = Renderizar(new MediatorFalso());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("+ Nueva subcontrata"));

        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nueva subcontrata").ClickAsync(new());
        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().NotBeEmpty());
        await cut.ComprobarQueCancelarSinCambiosCierraAsync(".drawer-pie", ".drawer-panel");

        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nueva subcontrata").ClickAsync(new());
        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().NotBeEmpty());
        await cut.Find(".drawer-cuerpo input.campo-input").InputAsync(new ChangeEventArgs { Value = "Andamios Nuevos S.L." });
        await cut.PulsarCancelarDelPieAsync(".drawer-pie");

        await cut.ComprobarQuePreguntaYDescartarAsync(".drawer-panel");
    }

    [Fact]
    public async Task Tras_corregir_una_incidencia_la_lista_se_vuelve_a_pedir_sin_recargar_la_pagina()
    {
        var mediador = new MediatorFalso { Subcontratas = [Subcontrata("Andamios Bidasoa S.L.", cumplimiento: 60)] };
        var cut = Renderizar(mediador);
        var consultasDeListaAntes = mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Count();
        var correccion = cut.FindComponent<CaeManager.Web.Features.Documentos.Components.CorreccionIncidenciaDocumental>();

        await cut.InvokeAsync(() => correccion.Instance.OnCorregida.InvokeAsync());

        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Should().HaveCount(consultasDeListaAntes + 1,
            "el recuento y el cumplimiento de la fila cambian al corregir: la lista se relee en sitio");
    }

    /// <summary>
    /// Con el filtro «Vencidos» en la última página y una sola fila en ella: corregir su incidencia la
    /// saca del filtro y la página pedida queda vacía aunque sigan quedando vencidas. La lista retrocede
    /// a la última página que existe; no enseña «ninguna coincide» con veinte coincidencias detrás.
    /// </summary>
    [Fact]
    public async Task Corregir_la_ultima_fila_de_la_ultima_pagina_filtrada_retrocede_a_la_pagina_que_existe()
    {
        var almacen = Enumerable.Range(1, 21)
            .Select(i => Subcontrata($"Subcontrata {i:00}", estado: EstadoDocumento.Vencido,
                vencidas: [Incidencia("Formación PRL", EstadoDocumento.Vencido)]))
            .ToList();
        var mediador = new MediatorFalso { Subcontratas = almacen };
        var cut = Renderizar(mediador);
        cut.Find(".franja-estado [data-estado='Vencido']").Click();
        await cut.FindAll(".paginador-pie-listado button").Single(b => b.GetAttribute("aria-label") == "Siguiente").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Select(e => e.TextContent.Trim())
            .Should().Equal(["Subcontrata 21"], "punto de partida: la página 2 tiene una sola fila"));

        almacen[20] = Subcontrata("Subcontrata 21", id: almacen[20].Id);
        var correccion = cut.FindComponent<CaeManager.Web.Features.Documentos.Components.CorreccionIncidenciaDocumental>();
        await cut.InvokeAsync(() => correccion.Instance.OnCorregida.InvokeAsync());

        cut.WaitForAssertion(() => cut.FindAll(".lista-filas-acordeon .enlace-nombre-fila").Should().HaveCount(20));
        cut.Find(".paginador-texto").TextContent.Should().EndWith("Mostrando 20 de 20");
        cut.FindAll(".paginador-inicio button").Should().BeEmpty("con una sola página ya no hay navegación");
        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Last().Pagina.Should().Be(1);
    }
}
