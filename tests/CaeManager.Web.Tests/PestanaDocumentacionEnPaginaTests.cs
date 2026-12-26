using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pasada visual de staging (2026-10-17): Empresa 360 › Documentación pintaba una lista con viñetas de disco. En página 360
/// (<c>EnPagina</c>) usa la gramática de los documentos de Trabajador 360 (tarjeta, fila con vigencia y pastilla de estado,
/// sin viñetas); el panel de 520 px conserva la lista de filas-botón.
/// </summary>
public class PestanaDocumentacionEnPaginaTests : BunitContext
{
    [Theory]
    [InlineData("GestorCae", EstadoDocumento.Vencido, "Venció el 06/11/2026", true)]
    [InlineData("GestorCae", EstadoDocumento.Proximo, "Caduca el 06/11/2026", true)]
    [InlineData("GestorCae", EstadoDocumento.SinConfirmar, "Falta la fecha de fin", true)]
    [InlineData("GestorCae", EstadoDocumento.Vigente, "Caduca el 06/11/2026", true)]
    [InlineData("GestorCae", EstadoDocumento.SinCaducidad, "Sin caducidad", true)]
    [InlineData("Consulta", EstadoDocumento.Vencido, "Venció el 06/11/2026", false)]
    [InlineData("Consulta", EstadoDocumento.SinConfirmar, "Falta la fecha de fin", false)]
    public async Task Empresa_conserva_la_fila_compacta_y_la_consulta_del_documento_por_rol(
        string rol, EstadoDocumento estado, string vigencia, bool gestionar)
    {
        this.ConRolDeEscritura(rol);
        var documento = new DocumentoListaDto(Guid.NewGuid(), AmbitoAplicacion.Empresa, "Ibertec GmbH",
            "Contrato de trabajo", new(2025, 1, 1), new(2026, 11, 6), estado, null, []);
        Services.AddScoped<IMediator>(_ => new MediatorFalso([documento]));
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddLocalization();
        var cut = Render<PestanaDocumentacion>(p => p.Add(x => x.Ambito, AmbitoAplicacion.Empresa)
            .Add(x => x.PropietarioId, Guid.NewGuid()).Add(x => x.EnPagina, true));
        var fila = cut.Find(".fila-relacion-compacta");
        fila.Children.Should().HaveCount(4);
        fila.QuerySelector(".fila-relacion-cifra")!.TextContent.Should().Be(vigencia);
        var acciones = fila.QuerySelectorAll(".fila-relacion-acciones button");
        acciones.Should().HaveCount(gestionar ? 1 : 0);
        if (gestionar) acciones[0].TextContent.Trim().Should().Be("Gestionar");
        await cut.Find(".fila-relacion-nombre").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        Services.GetRequiredService<ContextWorkspaceService>().FrameActual!.EntidadId.Should().Be(documento.Id);
    }

    private sealed class MediatorFalso(IReadOnlyList<DocumentoListaDto> documentos) : IMediator
    {
        public ListaSegura<ObtenerDocumentosQuery> Consultas { get; } = [];

        private ResultadoPaginado<DocumentoListaDto> Consultar(ObtenerDocumentosQuery consulta)
        {
            Consultas.Add(consulta);
            var encontrados = documentos.Where(d => consulta.Busqueda is null ||
                d.TipoDocumentoNombre.Contains(consulta.Busqueda, StringComparison.OrdinalIgnoreCase)).ToList();
            var filtrados = encontrados.Where(d => consulta.Estados is not { Count: > 0 } ||
                consulta.Estados.Contains(d.Estado)).ToList();
            return new ResultadoPaginado<DocumentoListaDto>(
                filtrados.Skip((consulta.Pagina - 1) * consulta.TamanoPagina).Take(consulta.TamanoPagina).ToList(),
                filtrados.Count, consulta.Pagina, consulta.TamanoPagina)
            {
                RecuentosPorEstado = consulta.ConRecuentosPorEstado
                    ? encontrados.GroupBy(d => d.Estado).ToDictionary(g => g.Key.ToString(), g => g.Count())
                    : null
            };
        }

        /// <summary>Retiene la respuesta de la siguiente consulta, ya calculada, hasta que el test la suelte.</summary>
        public TaskCompletionSource? RetenerSiguiente { get; set; }

        public bool FallaLaSiguiente { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is not ObtenerDocumentosQuery consulta)
                throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.");
            var respuesta = Consultar(consulta);
            if (FallaLaSiguiente)
            {
                FallaLaSiguiente = false;
                throw new InvalidOperationException("Lectura no disponible.");
            }
            var retenida = RetenerSiguiente;
            RetenerSiguiente = null;
            if (retenida is not null)
                await retenida.Task;
            return (TResponse)(object)respuesta;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private IRenderedComponent<PestanaDocumentacion> Renderizar(bool enPagina)
    {
        this.ConRolDeEscritura();
        var documentos = new List<DocumentoListaDto>
        {
            new(Guid.NewGuid(), AmbitoAplicacion.Empresa, "Ibertec GmbH", "Seguro de responsabilidad civil",
                new DateOnly(2025, 1, 1), new DateOnly(2026, 12, 31), EstadoDocumento.Vigente, null, []),
            new(Guid.NewGuid(), AmbitoAplicacion.Empresa, "Ibertec GmbH", "Certificado de la Seguridad Social",
                new DateOnly(2025, 1, 1), null, EstadoDocumento.Faltante, null, []),
        };
        Services.AddScoped<IMediator>(_ => new MediatorFalso(documentos));
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddLocalization();

        var cut = Render<PestanaDocumentacion>(p => p
            .Add(x => x.Ambito, AmbitoAplicacion.Empresa)
            .Add(x => x.PropietarioId, Guid.NewGuid())
            .Add(x => x.EnPagina, enPagina));
        cut.WaitForAssertion(() => cut.FindAll("li").Should().HaveCount(2));
        return cut;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_ficha_y_el_panel_cargan_los_documentos_por_severidad_hasta_completar_el_total(bool enPagina)
    {
        this.ConRolDeEscritura();
        var documentos = Enumerable.Range(1, 63).Select(i => new DocumentoListaDto(
            Guid.NewGuid(), AmbitoAplicacion.Empresa, "Empresa de prueba", i == 63 ? "Último certificado" : $"Tipo {i}",
            new(2025, 1, 1), i <= 50 ? new DateOnly(2027, 1, 1) : null,
            i <= 50 ? EstadoDocumento.Vigente : EstadoDocumento.SinCaducidad, null, [])).ToList();
        var mediador = new MediatorFalso(documentos);
        Services.AddSingleton<IMediator>(mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddLocalization();
        var propietario = Guid.NewGuid();
        var cut = Render<PestanaDocumentacion>(p => p.Add(x => x.Ambito, AmbitoAplicacion.Empresa)
            .Add(x => x.PropietarioId, propietario).Add(x => x.EnPagina, enPagina).Add(x => x.ConFiltros, enPagina));

        var lista = enPagina ? "li.fila-relacion" : ".workspace-lista-entidades li";
        cut.FindAll(lista).Should().HaveCount(50);
        cut.Find(".documentacion-paginacion [role=status]").TextContent.Should().Contain("50 de 63");
        if (enPagina)
            cut.FindAll(".documentacion-chip").Select(c => c.TextContent.Trim())
                .Should().Equal("Todos · 63", "Vigente · 50", "Sin caducidad · 13");
        await cut.FindAll(".documentacion-paginacion button").Single(b => b.TextContent.Trim() == "Cargar más documentos")
            .ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.FindAll(lista).Should().HaveCount(63);
        cut.FindAll(".documentacion-paginacion button").Should().BeEmpty();
        mediador.Consultas.Select(c => c.Pagina).Should().Equal(1, 2);
        mediador.Consultas.Should().OnlyContain(c => c.PropietarioId == propietario && c.Ambito == AmbitoAplicacion.Empresa
            && c.OrdenarPor == ObtenerDocumentosQuery.OrdenPorSeveridad && c.ConRecuentosPorEstado == enPagina && c.BuscarSoloPorTipo);
        if (!enPagina) return;

        await cut.FindAll(".documentacion-chip").Last().ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        mediador.Consultas.Last().Pagina.Should().Be(1);
        mediador.Consultas.Last().Estados.Should().Equal(EstadoDocumento.SinCaducidad);
        cut.FindAll(lista).Should().HaveCount(13);
        cut.FindAll(".documentacion-chip").First().TextContent.Should().Contain("63");
        await cut.Find(".buscador-lista input").InputAsync("certificado");
        mediador.Consultas.Last().Busqueda.Should().Be("certificado");
        cut.FindAll(lista).Should().ContainSingle().Which.TextContent.Should().Contain("Último certificado");
        cut.FindAll(".documentacion-chip").First().TextContent.Trim().Should().Be("Todos · 1");
    }

    private (IRenderedComponent<PestanaDocumentacion> Cut, MediatorFalso Mediador, List<DocumentoListaDto> Documentos) RenderizarEmpresaCon63Documentos()
    {
        this.ConRolDeEscritura();
        var documentos = Enumerable.Range(1, 63).Select(i => new DocumentoListaDto(
            Guid.NewGuid(), AmbitoAplicacion.Empresa, "Empresa de prueba", $"Tipo {i}",
            new(2025, 1, 1), i <= 50 ? new DateOnly(2027, 1, 1) : null,
            i <= 50 ? EstadoDocumento.Vigente : EstadoDocumento.SinCaducidad, null, [])).ToList();
        var mediador = new MediatorFalso(documentos);
        Services.AddSingleton<IMediator>(mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddLocalization();
        var cut = Render<PestanaDocumentacion>(p => p.Add(x => x.Ambito, AmbitoAplicacion.Empresa)
            .Add(x => x.PropietarioId, Guid.NewGuid()).Add(x => x.EnPagina, true).Add(x => x.ConFiltros, true));
        return (cut, mediador, documentos);
    }

    [Fact]
    public async Task Si_la_lista_cambia_entre_paginas_se_vuelve_a_leer_desde_el_principio()
    {
        var (cut, mediador, documentos) = RenderizarEmpresaCon63Documentos();
        documentos.RemoveAt(0);

        await cut.Find(".documentacion-paginacion button").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        mediador.Consultas.Select(c => c.Pagina).Should().Equal(1, 2, 1);
        cut.Find(".documentacion-paginacion [role=status]").TextContent.Should().Contain("50 de 62");
        cut.FindAll("li.fila-relacion .fila-relacion-nombre").Select(n => n.TextContent.Trim())
            .Should().Equal(Enumerable.Range(2, 50).Select(i => $"Tipo {i}"));
    }

    [Fact]
    public async Task Si_falla_la_pagina_siguiente_se_conserva_lo_cargado_y_se_puede_repetir()
    {
        var (cut, mediador, _) = RenderizarEmpresaCon63Documentos();
        mediador.FallaLaSiguiente = true;

        await cut.Find(".documentacion-paginacion button").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.FindAll("li.fila-relacion").Should().HaveCount(50);
        cut.Find(".documentacion-paginacion [role=alert]").TextContent.Should().Be("No se han podido cargar más documentos. Vuelve a intentarlo.");
        await cut.Find(".documentacion-paginacion button").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        cut.FindAll("li.fila-relacion").Should().HaveCount(63);
        cut.FindAll(".documentacion-paginacion [role=alert]").Should().BeEmpty();
        mediador.Consultas.Select(c => c.Pagina).Should().Equal(1, 2, 2);
    }

    [Fact]
    public async Task Una_respuesta_que_llega_tarde_no_sustituye_la_del_ultimo_filtro()
    {
        var (cut, mediador, _) = RenderizarEmpresaCon63Documentos();
        var retenida = new TaskCompletionSource();
        mediador.RetenerSiguiente = retenida;

        var primera = cut.FindAll(".documentacion-chip")[1].ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await cut.FindAll(".documentacion-chip")[2].ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        retenida.SetResult();
        await primera;

        cut.FindAll("li.fila-relacion").Should().HaveCount(13);
        cut.FindAll(".documentacion-chip")[2].GetAttribute("aria-pressed").Should().Be("true");
    }

    [Fact]
    public async Task Al_cambiar_de_ficha_no_se_arrastran_la_busqueda_ni_el_filtro()
    {
        var (cut, mediador, _) = RenderizarEmpresaCon63Documentos();
        await cut.FindAll(".documentacion-chip")[2].ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await cut.Find(".buscador-lista input").InputAsync("Tipo 6");
        mediador.Consultas.Last().Busqueda.Should().Be("Tipo 6");
        var otra = Guid.NewGuid();

        cut.Render(p => p.Add(x => x.PropietarioId, otra));

        var ultima = mediador.Consultas.Last();
        ultima.PropietarioId.Should().Be(otra);
        ultima.Busqueda.Should().BeNull();
        ultima.Estados.Should().BeNull();
    }

    /// <summary>
    /// Maqueta «Empresa 360» (B6.1): la pestaña Documentación lleva un chip por estado con su recuento y el buscador.
    /// Urgente y Próximo se leen los dos «Por vencer» y suman en un solo chip. Sin <c>ConFiltros</c>
    /// (otras fichas) la barra no existe.
    /// </summary>
    [Fact]
    public async Task Con_filtros_hay_un_chip_por_estado_con_recuento_y_el_buscador_acota_la_lista()
    {
        this.ConRolDeEscritura();
        var documentos = new List<DocumentoListaDto>
        {
            new(Guid.NewGuid(), AmbitoAplicacion.Empresa, "Ibertec GmbH", "Seguro de responsabilidad civil", new DateOnly(2025, 1, 1), new DateOnly(2026, 12, 31), EstadoDocumento.Vigente, null, []),
            new(Guid.NewGuid(), AmbitoAplicacion.Empresa, "Ibertec GmbH", "Certificado de la Seguridad Social", new DateOnly(2025, 1, 1), null, EstadoDocumento.Faltante, null, []),
            new(Guid.NewGuid(), AmbitoAplicacion.Empresa, "Ibertec GmbH", "Evaluación de riesgos", new DateOnly(2025, 1, 1), new DateOnly(2026, 11, 20), EstadoDocumento.Urgente, null, []),
            new(Guid.NewGuid(), AmbitoAplicacion.Empresa, "Ibertec GmbH", "Memoria preventiva", new DateOnly(2025, 1, 1), new DateOnly(2027, 1, 20), EstadoDocumento.Proximo, null, []),
        };
        Services.AddScoped<IMediator>(_ => new MediatorFalso(documentos));
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddLocalization();
        var cut = Render<PestanaDocumentacion>(p => p
            .Add(x => x.Ambito, AmbitoAplicacion.Empresa).Add(x => x.PropietarioId, Guid.NewGuid()).Add(x => x.EnPagina, true)
            .Add(x => x.ConFiltros, true).Add(x => x.PlaceholderBuscador, "Buscar documento de esta empresa…"));
        cut.WaitForAssertion(() => cut.FindAll("li.fila-relacion").Should().HaveCount(4));

        var chips = cut.FindAll(".documentacion-chip").Select(c => c.TextContent.Trim()).ToList();
        chips.Should().Equal("Todos · 4", "Pendiente · 1", "Por vencer · 2", "Vigente · 1");

        await cut.FindAll(".documentacion-chip").Single(c => c.TextContent.Contains("Por vencer")).ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        cut.FindAll("li.fila-relacion .fila-relacion-nombre").Select(n => n.TextContent.Trim())
            .Should().BeEquivalentTo("Evaluación de riesgos", "Memoria preventiva");

        await cut.FindAll(".documentacion-chip").First().ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        // CampoTexto notifica tras un debounce real de 300 ms (Task.Delay). Con Input() + WaitForAssertion (1 s por
        // defecto) el test competía contra ese temporizador: en un runner cargado la notificación llegaba tarde y
        // fallaba con «Check count: 1» (sin ningún render entre medias, issue #2065). InputAsync espera a que el
        // manejador termine, incluida la notificación al padre y su render, así que la aserción no depende del reloj.
        await cut.Find(".buscador-lista input[type=search]").InputAsync("seguridad");
        cut.FindAll("li.fila-relacion .fila-relacion-nombre").Select(n => n.TextContent.Trim())
            .Should().Equal("Certificado de la Seguridad Social");
    }

    /// <summary>
    /// Si al recargar desaparece el estado filtrado (p. ej. se corrige la única incidencia), el filtro vuelve a «Todos»:
    /// sin eso la lista quedaba vacía y ningún chip aparecía activo.
    /// </summary>
    [Fact]
    public async Task Con_filtros_si_tras_recargar_ya_no_hay_documentos_del_estado_filtrado_vuelve_a_Todos()
    {
        this.ConRolDeEscritura();
        var documentos = new List<DocumentoListaDto>
        {
            new(Guid.NewGuid(), AmbitoAplicacion.Empresa, "Ibertec GmbH", "Seguro de responsabilidad civil", new DateOnly(2025, 1, 1), new DateOnly(2026, 12, 31), EstadoDocumento.Vigente, null, []),
            new(Guid.NewGuid(), AmbitoAplicacion.Empresa, "Ibertec GmbH", "Certificado de la Seguridad Social", new DateOnly(2025, 1, 1), null, EstadoDocumento.Faltante, null, []),
        };
        Services.AddScoped<IMediator>(_ => new MediatorFalso(documentos));
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddLocalization();
        var propietario = Guid.NewGuid();
        var cut = Render<PestanaDocumentacion>(p => p
            .Add(x => x.Ambito, AmbitoAplicacion.Empresa).Add(x => x.PropietarioId, propietario).Add(x => x.EnPagina, true)
            .Add(x => x.ConFiltros, true));
        cut.WaitForAssertion(() => cut.FindAll("li.fila-relacion").Should().HaveCount(2));

        await cut.FindAll(".documentacion-chip").Single(c => c.TextContent.Contains("Pendiente")).ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        cut.FindAll("li.fila-relacion").Should().ContainSingle();

        documentos.RemoveAt(1);
        var correccion = cut.FindComponent<CorreccionIncidenciaDocumental>();
        await cut.InvokeAsync(() => correccion.Instance.OnCorregida.InvokeAsync());
        cut.FindAll("li.fila-relacion").Should().ContainSingle();
        cut.FindAll(".documentacion-chip").First().GetAttribute("aria-pressed").Should().Be("true");

        cut.Render(p => p.Add(x => x.PropietarioId, Guid.NewGuid()));

        cut.WaitForAssertion(() =>
        {
            cut.FindAll("li.fila-relacion").Should().ContainSingle();
            cut.FindAll(".documentacion-chip").First().GetAttribute("aria-pressed").Should().Be("true");
        });
    }

    [Fact]
    public void Sin_filtros_la_pestana_no_pinta_barra_de_chips_ni_buscador()
    {
        var cut = Renderizar(enPagina: true);

        cut.FindAll(".documentacion-barra").Should().BeEmpty();
        cut.FindAll(".buscador-lista").Should().BeEmpty();
    }
    [Fact]
    public void En_pagina_los_documentos_son_filas_de_una_tarjeta_con_vigencia_y_pastilla_de_estado()
    {
        var cut = Renderizar(enPagina: true);

        cut.FindAll(".lista-relaciones-tarjeta").Should().ContainSingle();
        cut.FindAll(".workspace-lista-entidades").Should().BeEmpty("esa lista es la de filas-botón del panel y salía con viñetas en la página");

        var filas = cut.FindAll("li.fila-relacion");
        filas.Should().HaveCount(2);
        filas[0].QuerySelector(".fila-relacion-nombre")!.TextContent.Trim().Should().Be("Seguro de responsabilidad civil");
        filas[0].QuerySelector(".fila-relacion-cifra")!.TextContent.Trim().Should().Be("Caduca el 31/12/2026");
        filas[0].QuerySelector(".fila-relacion-estado [data-pieza=pastilla]")!.TextContent.Trim().Should().Be(EstadoDocumentoUi.Texto(EstadoDocumento.Vigente));
        filas[1].QuerySelector(".fila-relacion-cifra")!.TextContent.Trim().Should().Be("Falta la fecha de vencimiento");
        filas.Should().OnlyContain(f => f.ClassList.Contains("fila-relacion-compacta"));
        var gestionarVigente = filas[0].QuerySelector(".fila-relacion-acciones button")!;
        gestionarVigente.TextContent.Trim().Should().Be("Gestionar");
        gestionarVigente.ClassList.Should().Contain("gestionar-discreto");
        // Mismo patrón que Centro 360 › Trabajadores (#2142): botón secundario, no enlace de texto.
        filas.Select(f => f.QuerySelector(".fila-relacion-acciones button")!).Should()
            .OnlyContain(b => b.ClassList.Contains("boton-secundario") && b.ClassList.Contains("accion-gestionar-documento"));
        filas[1].QuerySelector(".fila-relacion-acciones button")!.TextContent.Trim().Should().Be("Gestionar");
    }

    /// <summary>En la página 360 el panel se abre sobre el Documento; dentro del panel el Documento se apila sobre la entidad.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task Abrir_un_documento_reemplaza_el_panel_en_pagina_y_lo_apila_en_el_panel(bool enPagina, int framesEsperados)
    {
        var cut = Renderizar(enPagina);
        var servicio = Services.GetRequiredService<ContextWorkspaceService>();
        await servicio.AbrirAsync(EntidadWorkspace.Empresa, Guid.NewGuid(), "Ibertec GmbH", "informacion");

        var objetivo = enPagina
            ? cut.Find("li.fila-relacion .fila-relacion-nombre")
            : cut.Find(".workspace-fila-entidad");
        await objetivo.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        servicio.Pila.Should().HaveCount(framesEsperados);
        servicio.FrameActual!.Tipo.Should().Be(EntidadWorkspace.Documento);
    }

    [Fact]
    public void Sin_EnPagina_el_panel_conserva_la_lista_de_filas_boton()
    {
        var cut = Renderizar(enPagina: false);

        cut.FindAll(".workspace-lista-entidades").Should().ContainSingle();
        cut.FindAll("li.fila-relacion").Should().BeEmpty();
    }
}
