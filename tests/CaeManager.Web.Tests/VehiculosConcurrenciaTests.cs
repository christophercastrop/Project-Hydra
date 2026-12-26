using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontratasParaSelector;
using CaeManager.Application.Vehiculos.Commands.CrearVehiculo;
using CaeManager.Application.Vehiculos.Commands.EliminarVehiculo;
using CaeManager.Application.Vehiculos.Commands.EliminarVehiculos;
using CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculos;
using CaeManager.Domain.Common;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Vehiculos.Pages;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Carreras del proveedor de la rejilla y guardas de reentrada de
/// <c>Vehiculos.razor.cs</c> (borrado individual y en lote). Las esperas
/// retenidas se liberan desde InvokeAsync para observar su continuación.
/// </summary>
public class VehiculosConcurrenciaTests : BunitContext
{
    [Fact]
    public async Task Buscar_y_ordenar_con_navegacion_pendiente_conserva_ambos_parametros_y_descarta_la_respuesta_vieja()
    {
        var navigation = new NavegacionRetenida();
        Services.AddSingleton<NavigationManager>(navigation);
        var (cut, m) = Renderizar(Vehiculo("Inicial"));
        navigation.Retener = true;
        var espera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        m.ResultadosPorBusqueda["furgo"] = ([Vehiculo("Respuesta vieja")], 99);
        m.Retener = x => x is ObtenerVehiculosQuery { Busqueda: "furgo" } q && q.OrdenarPor != "Modelo" ? espera.Task : null;
        var caja = cut.FindComponents<CampoTexto>().First(c => c.Instance.Placeholder?.StartsWith("Filtrar esta pantalla") == true);
        var buscar = cut.InvokeAsync(() => caja.Instance.ValorChanged.InvokeAsync("furgo"));
        try
        {
            cut.WaitForAssertion(() => m.Enviadas.OfType<ObtenerVehiculosQuery>().Should().Contain(q => q.Busqueda == "furgo"));
            buscar.IsCompleted.Should().BeFalse("la primera respuesta sigue retenida");
            m.ResultadosPorBusqueda["furgo"] = ([Vehiculo("Respuesta vigente")], 1);
            await CabeceraVehiculoFase1(cut, "Modelo").QuerySelector("button.col-title")!.ClickAsync(new MouseEventArgs());
            var destino = navigation.Destinos.Last();
            var parametros = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(destino).Query);
            parametros["q"].ToString().Should().Be("furgo");
            parametros["orden"].ToString().Should().Be("modelo");
            UltimoOrdenVehiculoFase1(m).Busqueda.Should().Be("furgo");
            await cut.InvokeAsync(() => navigation.Confirmar(navigation.Destinos[^2]));
            await cut.InvokeAsync(() => navigation.Confirmar(destino));
            navigation.Uri.Should().Be(destino);
            m.ResultadosPorBusqueda["furgo"] = ([Vehiculo("Respuesta vieja")], 99);
        }
        finally
        {
            espera.TrySetResult();
            await buscar;
        }
        cut.Markup.Should().Contain("Respuesta vigente").And.NotContain("Respuesta vieja");
        cut.Find(".paginador-texto").TextContent.Should().Contain("Mostrando 1 de 1");
    }

    public VehiculosConcurrenciaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        // Los textos de Vehículos salen de IStringLocalizer<TextosVehiculos>.
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    private sealed class MediadorFalso : IMediator
    {
        /// <summary>
        /// Resultados fijados por término de búsqueda (cadena vacía = sin
        /// filtro): una respuesta retenida devuelve siempre lo que se fijó
        /// para SU búsqueda, sin importar cuánto tarde en resolverse ni qué
        /// otra búsqueda se haya disparado mientras tanto. El total va
        /// separado de los elementos (como en la paginación real) para poder
        /// distinguir, en la aserción, un total que QuickGrid no protege por
        /// su cuenta —a diferencia de las filas, que sí— del total vigente.
        /// </summary>
        public Dictionary<string, (List<VehiculoListaDto> Elementos, int Total)> ResultadosPorBusqueda { get; } = [];
        public Result Baja { get; set; } = Result.Exito();
        public Result<ResultadoEliminacionLoteDto> BajaLote { get; set; } = Result.Exito(new ResultadoEliminacionLoteDto(1, []));
        public Func<object, Task?>? Retener { get; set; }
        public ListaSegura<object> Enviadas { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];

        public async Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            Tokens.Add(cancellationToken);
            if (Retener?.Invoke(request) is { } espera) await espera;

            // El switch tiene ramas de tipos distintos, asi que se unifica en
            // object? y se convierte una sola vez: sin esto, CS0029 por rama.
            object? valor = request switch
            {
                ObtenerClientesAutorizadosQuery => (object)Array.Empty<ClienteAutorizadoDto>(),
                ObtenerEmpresasParaSelectorQuery => Array.Empty<EmpresaSelectorDto>(),
                ObtenerSubcontratasParaSelectorQuery => Array.Empty<SubcontrataSelectorDto>(),
                ObtenerVehiculosQuery q => Paginado(q),
                EliminarVehiculoCommand => Baja,
                EliminarVehiculosCommand => BajaLote,
                RestaurarVehiculoCommand => Result.Exito(),
                _ => throw new NotSupportedException(request.GetType().Name)
            };
            return (T)valor!;
        }

        private ResultadoPaginado<VehiculoListaDto> Paginado(ObtenerVehiculosQuery q)
        {
            var (elementos, total) = ResultadosPorBusqueda.GetValueOrDefault(q.Busqueda ?? string.Empty, ([], 0));
            return new ResultadoPaginado<VehiculoListaDto>(elementos, total, q.Pagina, q.TamanoPagina);
        }

        public Task Send<T>(T request, CancellationToken ct = default) where T : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken ct = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> r, CancellationToken ct = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task Publish(object n, CancellationToken ct = default) => Task.CompletedTask;
        public Task Publish<T>(T n, CancellationToken ct = default) where T : INotification => Task.CompletedTask;
    }

    private (IRenderedComponent<Vehiculos> Cut, MediadorFalso Mediador) Renderizar(params VehiculoListaDto[] vehiculos)
    {
        var m = new MediadorFalso();
        m.ResultadosPorBusqueda[string.Empty] = (vehiculos.ToList(), vehiculos.Length);
        Services.AddScoped<IMediator>(_ => m);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<IValidator<CrearVehiculoCommand>>(_ => new InlineValidator<CrearVehiculoCommand>());
        Services.GetRequiredService<NavigationManager>().NavigateTo("vehiculos");
        var cut = Render<Vehiculos>();
        cut.WaitForState(() => cut.FindAll("tbody a.boton-360-pagina").Count > 0);
        return (cut, m);
    }

    private static IElement Boton(IRenderedComponent<Vehiculos> cut, string texto) =>
        cut.FindAll("button").Where(x => x.TextContent.Trim() == texto).Should().ContainSingle().Subject;

    private static VehiculoListaDto Vehiculo(string nombre) =>
        new(Guid.NewGuid(), nombre, "Transit", "1234-ABC", "Montajes Ebro S.L.");

    private static DialogoConfirmacion DialogoEliminarLote(IRenderedComponent<Vehiculos> cut) =>
        cut.FindComponents<DialogoConfirmacion>().Single(x => x.Instance.Titulo.Contains("vehículo(s)?")).Instance;

    [Fact]
    public void Consulta_ve_la_lista_sin_seleccion_multiple_porque_el_lote_solo_elimina()
    {
        // La selección solo alimenta «Eliminar seleccionados» (EliminarVehiculosCommand, ICommand
        // que AutorizacionEscrituraBehavior deniega a Consulta): sin eso, no se ofrece el modo.
        this.ConRolDeEscritura(Roles.Consulta);
        var (cut, _) = Renderizar(Vehiculo("Furgoneta de obra"));

        cut.Markup.Should().Contain("Furgoneta de obra", "la lista es lectura: la fila se ve");
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Selección múltiple");
        cut.FindAll("tbody tr:has(button.enlace-nombre-fila)").Should().ContainSingle();
        cut.FindAll("button[aria-label='Selección múltiple']").Should().BeEmpty();
        cut.FindAll("input[type=checkbox]").Should().BeEmpty();
    }

    /// <summary>
    /// Con ?q=… en la URL, la lista nunca se pide sin filtro. OnInitializedAsync deja <c>_resolviendoEmpresa</c> en
    /// false antes de esperar sus selectores y ComponentBase no corre OnParametersSet (donde la búsqueda se lee
    /// de la URL) hasta que termina: el primer render, hecho con los selectores en vuelo, cargaba el listado entero
    /// y la sincronización posterior ponía la búsqueda sin recargar. En el navegador era una carrera
    /// (VistaRecordadaE2ETests.Vehiculos_recuerda_el_orden…, intermitente en la cola de fusión); aquí se retiene
    /// el selector para fijarla.
    /// </summary>
    [Fact]
    public async Task Con_q_en_la_url_y_los_selectores_en_vuelo_la_lista_nunca_se_pide_sin_filtro()
    {
        var m = new MediadorFalso();
        var enTransit = Vehiculo("Transit de obra");
        m.ResultadosPorBusqueda[string.Empty] = ([Vehiculo("Furgoneta cualquiera")], 1);
        m.ResultadosPorBusqueda["Transit"] = ([enTransit], 1);
        var selectoresLiberados = new TaskCompletionSource();
        m.Retener = peticion => peticion is ObtenerEmpresasParaSelectorQuery ? selectoresLiberados.Task : null;
        Services.AddScoped<IMediator>(_ => m);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<IValidator<CrearVehiculoCommand>>(_ => new InlineValidator<CrearVehiculoCommand>());
        Services.GetRequiredService<NavigationManager>().NavigateTo("vehiculos?q=Transit");

        var cut = Render<Vehiculos>();
        await cut.InvokeAsync(() => selectoresLiberados.SetResult());
        cut.WaitForState(() => cut.FindAll("tbody a.boton-360-pagina").Count > 0);

        m.Enviadas.OfType<ObtenerVehiculosQuery>().Should().NotBeEmpty();
        m.Enviadas.OfType<ObtenerVehiculosQuery>().Should().OnlyContain(q => q.Busqueda == "Transit",
            "la búsqueda de la URL se lee antes de la primera carga");
        cut.Markup.Should().Contain("Transit de obra").And.NotContain("Furgoneta cualquiera");
    }

    // --- Fila sin menú «⋯» (patrón de listados, 2026-10-08) --------------------------------------

    /// <summary>
    /// La fila no lleva menú. El nombre es el botón que abre la vista rápida —el panel del
    /// Context Workspace, ya no un drawer propio—, y la fila lleva «fila-pulsable», la marca con
    /// la que atajos-lista.js pulsa ese botón al hacer clic en cualquier otro punto (QuickGrid no
    /// ofrece clic de fila: esa mitad solo la prueba el E2E). A la página Vehículo 360 se va con
    /// el icono 360 del final de la fila, que es un enlace real.
    /// </summary>
    [Fact]
    public async Task La_fila_no_lleva_menu_su_nombre_abre_la_vista_rapida_y_el_icono_360_enlaza_a_la_pagina()
    {
        var furgoneta = Vehiculo("Furgoneta de obra");
        var (cut, _) = Renderizar(furgoneta);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();

        cut.FindAll("tbody .menu-acciones-disparador").Should().BeEmpty("la fila no lleva menú «⋯»");
        cut.Find("tbody tr").ClassList.Should().Contain("fila-pulsable");
        cut.Find("tbody a.boton-360-pagina").GetAttribute("href").Should().Be($"/vehiculos/{furgoneta.Id}");
        workspace.FrameActual.Should().BeNull("punto de partida: ningún panel abierto");

        var nombre = cut.Find("tbody button.nombre-abre-vista-rapida");
        nombre.GetAttribute("aria-label").Should().Be("Abrir la vista rápida de Furgoneta de obra");
        await nombre.ClickAsync(new MouseEventArgs());

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Vehiculo, furgoneta.Id, "Furgoneta de obra", "informacion"));
    }

    /// <summary>La matrícula se copia con un clic desde la fila, con nombre accesible que dice qué copia.</summary>
    [Fact]
    public void La_matricula_de_la_fila_es_copiable()
    {
        var (cut, _) = Renderizar(Vehiculo("Furgoneta de obra"));

        var copiable = cut.FindAll("tbody .boton-copiar-en-linea").Should().ContainSingle().Subject;
        copiable.TextContent.Trim().Should().Be("1234-ABC");
        copiable.GetAttribute("aria-label").Should().Be("Copiar la matrícula 1234-ABC");
    }

    /// <summary>
    /// La baja de un vehículo solo existe en la selección múltiple: ni la fila ni la página
    /// conservan un diálogo de baja individual.
    /// </summary>
    [Fact]
    public async Task Eliminar_solo_existe_en_la_seleccion_multiple()
    {
        var furgoneta = Vehiculo("Furgoneta de obra");
        var (cut, m) = Renderizar(furgoneta, Vehiculo("Camión grúa"));
        m.BajaLote = Result.Exito(new ResultadoEliminacionLoteDto(1, [], [furgoneta.Id]));
        // El de borrar un filtro guardado es de la pieza compartida de la barra, no una baja de vehículo.
        var deFiltrosGuardados = cut.FindComponent<FiltrosGuardadosDeListado>()
            .FindComponents<DialogoConfirmacion>().Select(d => d.Instance).ToList();
        deFiltrosGuardados.Should().ContainSingle();
        // Y el del formulario de alta ofrece restaurar un vehículo eliminado: tampoco es una baja.
        var delAlta = cut.FindComponent<DrawerFormulario>().FindComponents<DialogoConfirmacion>().Select(d => d.Instance).ToList();
        delAlta.Should().ContainSingle().Which.Titulo.Should().Be("¿Restaurar el vehículo eliminado?");
        cut.FindComponents<DialogoConfirmacion>().Where(d => !deFiltrosGuardados.Contains(d.Instance) && !delAlta.Contains(d.Instance))
            .Should().ContainSingle("de baja solo queda el diálogo del lote");

        await cut.Find("button[aria-label='Selección múltiple']").ClickAsync(new MouseEventArgs());
        await cut.Find("input[aria-label^='Seleccionar el vehículo Furgoneta de obra']").ChangeAsync(new ChangeEventArgs { Value = true });
        await Boton(cut, "Eliminar seleccionados").ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar").ClickAsync(new MouseEventArgs());

        m.Enviadas.OfType<EliminarVehiculoCommand>().Should().BeEmpty("la baja individual ya no tiene productor en la lista");
        m.Enviadas.OfType<EliminarVehiculosCommand>().Single().Ids.Should().Equal([furgoneta.Id]);
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle(x => x.TextoAccion == "Deshacer");
    }

    [Fact]
    public async Task Enter_abre_la_vista_rapida_de_la_fila_enfocada()
    {
        var camion = Vehiculo("Camión grúa");
        var (cut, _) = Renderizar(Vehiculo("Furgoneta de obra"), camion);
        var atajos = cut.FindComponent<AtajosListaTeclado>();

        await cut.InvokeAsync(() => atajos.Instance.OnAtajo.InvokeAsync("j"));
        await cut.InvokeAsync(() => atajos.Instance.OnAtajo.InvokeAsync("j"));
        await cut.InvokeAsync(() => atajos.Instance.OnAtajo.InvokeAsync("Enter"));

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual
            .Should().Be(new WorkspaceFrame(EntidadWorkspace.Vehiculo, camion.Id, "Camión grúa", "informacion"));
    }

    /// <summary>
    /// Tecla «e»: la vista rápida de la fila enfocada, ya en edición. La petición queda en el
    /// servicio para que el panel la atienda (y solo para esa ficha).
    /// </summary>
    [Fact]
    public async Task La_tecla_e_abre_la_vista_rapida_de_la_fila_enfocada_pidiendo_edicion()
    {
        var furgoneta = Vehiculo("Furgoneta de obra");
        var (cut, _) = Renderizar(furgoneta);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        var atajos = cut.FindComponent<AtajosListaTeclado>();

        await cut.InvokeAsync(() => atajos.Instance.OnAtajo.InvokeAsync("e"));
        workspace.FrameActual.Should().BeNull("sin fila enfocada ni panel abierto, «e» no tiene qué editar");

        await cut.InvokeAsync(() => atajos.Instance.OnAtajo.InvokeAsync("j"));
        await cut.InvokeAsync(() => atajos.Instance.OnAtajo.InvokeAsync("e"));

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Vehiculo, furgoneta.Id, "Furgoneta de obra", "informacion"));
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Vehiculo, Guid.NewGuid()).Should().BeFalse("la petición es de esa ficha");
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Vehiculo, furgoneta.Id).Should().BeTrue();
    }

    /// <summary>
    /// Sin fila enfocada, «e» edita la ficha que esté abierta, aunque su vehículo no esté en la
    /// página (el filtro lo dejó fuera): el nombre sale del frame abierto.
    /// </summary>
    [Fact]
    public async Task La_tecla_e_sin_fila_enfocada_edita_la_ficha_abierta_aunque_no_este_en_la_lista()
    {
        var fueraDeLaLista = Guid.NewGuid();
        var (cut, _) = Renderizar(Vehiculo("Furgoneta de obra"));
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Vehiculo, fueraDeLaLista, "Camión grúa", "documentacion"));

        await cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.OnAtajo.InvokeAsync("e"));

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Vehiculo, fueraDeLaLista, "Camión grúa", "informacion"));
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Vehiculo, fueraDeLaLista).Should().BeTrue();
    }

    /// <summary>En lote, un único «Deshacer» para todo el lote, y restaura solo los que el lote sí eliminó.</summary>
    [Fact]
    public async Task Eliminar_en_lote_ofrece_un_unico_Deshacer_que_restaura_los_que_cayeron()
    {
        var furgoneta = Vehiculo("Furgoneta de obra");
        var (cut, m) = Renderizar(furgoneta, Vehiculo("Camión grúa"));
        m.BajaLote = Result.Exito(new ResultadoEliminacionLoteDto(1, [], [furgoneta.Id]));

        await cut.Find("button[aria-label='Selección múltiple']").ClickAsync(new MouseEventArgs());
        await cut.FindAll("input[type=checkbox]")[1].ChangeAsync(true);
        await Boton(cut, "Eliminar seleccionados").ClickAsync(new MouseEventArgs());
        var dialogo = DialogoEliminarLote(cut);
        await cut.InvokeAsync(() => dialogo.OnConfirmar.InvokeAsync());

        var avisos = Services.GetRequiredService<ToastService>();
        var aviso = avisos.Mensajes.Single(x => x.TextoAccion == "Deshacer");

        await cut.InvokeAsync(() => avisos.EjecutarAccionAsync(aviso.Id));

        m.Enviadas.OfType<RestaurarVehiculoCommand>().Select(c => c.Id).Should().Equal([furgoneta.Id]);
    }

    [Fact]
    public async Task Dos_invocaciones_del_OnConfirmar_del_dialogo_de_lote_mandan_un_solo_borrado()
    {
        var espera = new TaskCompletionSource();
        var (cut, m) = Renderizar(Vehiculo("Furgoneta de obra"), Vehiculo("Camión grúa"));
        m.Retener = x => x is EliminarVehiculosCommand ? espera.Task : null;

        // Activa "Selección múltiple" (los checkboxes de fila solo se pintan
        // con esto activo) y marca la primera fila.
        await cut.Find("button[aria-label='Selección múltiple']").ClickAsync(new MouseEventArgs());
        await cut.FindAll("input[type=checkbox]")[1].ChangeAsync(true);
        await Boton(cut, "Eliminar seleccionados").ClickAsync(new MouseEventArgs());

        var dialogo = DialogoEliminarLote(cut);

        var primero = cut.InvokeAsync(() => dialogo.OnConfirmar.InvokeAsync());
        var segundo = cut.InvokeAsync(() => dialogo.OnConfirmar.InvokeAsync());

        m.Enviadas.OfType<EliminarVehiculosCommand>().Should().ContainSingle(
            "la guarda de la página también cubre llamadores que no son el botón del diálogo");
        await cut.InvokeAsync(espera.SetResult); await primero; await segundo;
        m.Enviadas.OfType<EliminarVehiculosCommand>().Should().ContainSingle();
    }

    /// <summary>
    /// QuickGrid ya protege sus propias filas frente a un provider superado
    /// (ver el comentario de <c>ProveerElementosAsync</c>): una aserción sobre
    /// el texto de las filas pasaría con o sin la guarda de generación de la
    /// página. Lo que SOLO protege esa guarda es el estado que la página
    /// escribe aparte —aquí, el total del paginador, deliberadamente distinto
    /// del recuento de filas de cada búsqueda— así que la aserción se hace
    /// sobre <c>.paginador-texto</c>, no sobre el marcado de la rejilla.
    /// </summary>
    [Fact]
    public async Task La_respuesta_de_una_busqueda_ya_abandonada_no_pisa_el_total_de_la_busqueda_vigente()
    {
        var espera = new TaskCompletionSource();
        var (cut, m) = Renderizar(Vehiculo("Furgoneta de obra"), Vehiculo("Camión grúa"));
        m.ResultadosPorBusqueda["furgo"] = ([Vehiculo("Furgoneta de obra")], 99);
        m.ResultadosPorBusqueda["camion"] = ([Vehiculo("Camión grúa")], 1);
        m.Retener = x => x is ObtenerVehiculosQuery q && q.Busqueda == "furgo" ? espera.Task : null;

        var caja = cut.FindComponents<CampoTexto>().First(c => c.Instance.Placeholder?.StartsWith("Filtrar esta pantalla") == true);
        var primeraBusqueda = cut.InvokeAsync(() => caja.Instance.ValorChanged.InvokeAsync("furgo"));
        m.Enviadas.OfType<ObtenerVehiculosQuery>().Should().Contain(q => q.Busqueda == "furgo", "la primera búsqueda quedó retenida");

        await cut.InvokeAsync(() => caja.Instance.ValorChanged.InvokeAsync("camion"));
        cut.Find(".paginador-texto").TextContent.Should().Contain("Mostrando 1 de 1");

        await cut.InvokeAsync(espera.SetResult);
        await primeraBusqueda;

        cut.Find(".paginador-texto").TextContent.Should().Contain("Mostrando 1 de 1", "el total vigente es el de 'camion'")
            .And.NotContain("99 vehículo(s)", "la respuesta tardía de 'furgo' ya no es la carga vigente");
    }

    /// <summary>
    /// Baja en lote: se retira la ficha si su vehículo iba en el lote y cayó
    /// alguno; no se toca si era de otro vehículo ni si el lote no eliminó nada.
    /// </summary>
    [Theory]
    [InlineData(true, 1, false)]  // iba en el lote, cayó: se retira
    [InlineData(false, 1, true)]  // no iba en el lote: se queda
    [InlineData(true, 0, true)]   // iba en el lote pero no cayó nada: se queda
    public async Task Eliminar_en_lote_retira_la_ficha_abierta_solo_si_su_vehiculo_iba_y_cayo_alguno(
        bool ibaEnElLote, int eliminados, bool seQuedaAbierta)
    {
        var elegido = Vehiculo("Furgoneta de obra");
        var otro = Vehiculo("Camión grúa");
        var (cut, m) = Renderizar(elegido, otro);
        m.BajaLote = Result.Exito(new ResultadoEliminacionLoteDto(eliminados, []));
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        var abierto = ibaEnElLote ? elegido : otro;
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Vehiculo, abierto.Id, "Ficha abierta", "informacion"));
        workspace.EstaAbierto.Should().BeTrue("control positivo: la ficha estaba abierta");

        await cut.Find("button[aria-label='Selección múltiple']").ClickAsync(new MouseEventArgs());
        await cut.Find("input[aria-label^='Seleccionar el vehículo Furgoneta de obra']").ChangeAsync(new ChangeEventArgs { Value = true });
        await Boton(cut, "Eliminar seleccionados").ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar").ClickAsync(new MouseEventArgs());

        m.Enviadas.OfType<EliminarVehiculosCommand>().Single().Ids.Should().Equal([elegido.Id],
            "el caso solo vale si el lote pidió ese vehículo y ninguno más");
        workspace.EstaAbierto.Should().Be(seQuedaAbierta);
    }

    // Insertar dentro de VehiculosConcurrenciaTests. Añadir using AngleSharp.Dom y CaeManager.Domain.Documentos si faltan.
    public static IEnumerable<object[]> CamposOrdenVehiculoFase1()
    {
        foreach (var campo in new[] { "Nombre", "NumeroPlaca" })
            foreach (var misma in new[] { false, true })
                foreach (var descendente in new[] { false, true })
                    yield return [campo, misma, descendente];
    }

    [Theory]
    [MemberData(nameof(CamposOrdenVehiculoFase1))]
    public async Task Opciones_nativas_envian_el_campo_real_y_el_sentido_del_vehiculo(
        string campo, bool mismaColumna, bool descendente)
    {
        var (cut, m) = Renderizar(Vehiculo("Furgoneta contractual"));
        var previo = campo == "Nombre" ? "NumeroPlaca" : "Nombre";
        await ElegirOrdenVehiculoFase1(cut, previo);
        await FijarSentidoVehiculoFase1(cut, m, mismaColumna ? "Vehículo" : "Modelo", descendente);
        UltimoOrdenVehiculoFase1(m).OrdenarPor.Should().Be(mismaColumna ? previo : "Modelo");
        UltimoOrdenVehiculoFase1(m).Descendente.Should().Be(descendente);
        var antes = m.Enviadas.OfType<ObtenerVehiculosQuery>().Count();
        await ElegirOrdenVehiculoFase1(cut, campo);
        cut.WaitForAssertion(() =>
        {
            m.Enviadas.OfType<ObtenerVehiculosQuery>().Should().HaveCount(antes + 1);
            UltimoOrdenVehiculoFase1(m).OrdenarPor.Should().Be(campo);
            UltimoOrdenVehiculoFase1(m).Descendente.Should().Be(mismaColumna && descendente);
        });
    }

    [Fact]
    public async Task Nombre_y_modelo_en_una_celda_conservan_matricula_tinte_y_foco()
    {
        var vencido = Vehiculo("Furgoneta roja") with { Modelo = "Transit contractual", EstadoDocumental = EstadoDocumento.Vencido };
        var urgente = Vehiculo("Camión amarillo") with { EstadoDocumental = EstadoDocumento.Urgente };
        var neutro = Vehiculo("Turismo neutro") with { EstadoDocumental = EstadoDocumento.Vigente };
        var (cut, m) = Renderizar(vencido, urgente, neutro);
        m.Enviadas.OfType<ObtenerVehiculosQuery>().Should().NotBeEmpty();
        var filas = cut.FindAll("tbody tr:has(button.enlace-nombre-fila)");
        filas.Should().HaveCount(3);
        cut.Find(".cabecera-pagina .cabecera-listado-contador").TextContent.Trim().Should().Be("3");
        // La identidad lleva el nombre y, debajo, la matrícula; el modelo tiene su propia columna.
        filas[0].QuerySelectorAll("td").Single(td => td.TextContent.Contains(vencido.Nombre))
            .TextContent.Should().Contain(vencido.NumeroPlaca);
        filas[0].QuerySelectorAll("td").Select(td => td.TextContent.Trim()).Should().Contain(vencido.Modelo);
        filas[0].ClassList.Should().Contain("fila-tintada-peligro");
        filas[1].ClassList.Should().Contain("fila-tintada-aviso");
        filas[2].ClassList.Should().NotContain("fila-tintada-peligro").And.NotContain("fila-tintada-aviso");
        await cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.OnAtajo.InvokeAsync("j"));
        cut.FindAll("tbody tr:has(button.enlace-nombre-fila)")[0].ClassList.Should().Contain("fila-enfocada").And.Contain("fila-tintada-peligro");
        await cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.OnAtajo.InvokeAsync("j"));
        cut.FindAll("tbody tr:has(button.enlace-nombre-fila)")[0].ClassList.Should().NotContain("fila-enfocada").And.Contain("fila-tintada-peligro");
        cut.FindAll("tbody tr:has(button.enlace-nombre-fila)")[1].ClassList.Should().Contain("fila-enfocada").And.Contain("fila-tintada-aviso");
    }

    [Fact]
    public async Task Retirar_vehiculos_durante_orden_pendiente_no_reconsulta()
    {
        var (cut, m) = Renderizar(Vehiculo("Furgoneta contractual"));
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        m.Retener = x => x is ObtenerVehiculosQuery { OrdenarPor: "NumeroPlaca" } ? retenida.Task : null;
        Task? cambiar = null;
        var huboError = false;
        var antes = 0;
        try
        {
            cambiar = ElegirOrdenVehiculoFase1(cut, "NumeroPlaca");
            cut.WaitForAssertion(() => UltimoOrdenVehiculoFase1(m).OrdenarPor.Should().Be("NumeroPlaca"));
            antes = m.Enviadas.OfType<ObtenerVehiculosQuery>().Count();
            var token = m.Tokens[m.Enviadas.FindLastIndex(x => x is ObtenerVehiculosQuery)];
            token.CanBeCanceled.Should().BeTrue();
            token.IsCancellationRequested.Should().BeFalse();
            await CierreDePagina.CerrarPaginaAsync(cut, this);
            token.IsCancellationRequested.Should().BeTrue();
        }
        catch
        {
            huboError = true;
            throw;
        }
        finally
        {
            retenida.TrySetResult();
            if (cambiar is not null)
            {
                try { await cambiar; }
                catch when (huboError) { /* Conserva el error original si la liberación también falla. */ }
            }
        }
        m.Enviadas.OfType<ObtenerVehiculosQuery>().Should().HaveCount(antes);
        // La copia integrada registra Tokens junto a Enviadas; no atribuye cobertura a HideColumnOptionsAsync.
    }

    private static ObtenerVehiculosQuery UltimoOrdenVehiculoFase1(MediadorFalso m) =>
        m.Enviadas.OfType<ObtenerVehiculosQuery>().Last();

    private static IElement CabeceraVehiculoFase1(IRenderedComponent<Vehiculos> cut, string titulo) =>
        cut.FindAll("thead th").Single(th => th.TextContent.Trim().StartsWith(titulo, StringComparison.Ordinal));

    private static async Task FijarSentidoVehiculoFase1(
        IRenderedComponent<Vehiculos> cut, MediadorFalso m, string titulo, bool descendente)
    {
        await CabeceraVehiculoFase1(cut, titulo).QuerySelector("button.col-title")!.ClickAsync(new MouseEventArgs());
        if (UltimoOrdenVehiculoFase1(m).Descendente != descendente)
            await CabeceraVehiculoFase1(cut, titulo).QuerySelector("button.col-title")!.ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => UltimoOrdenVehiculoFase1(m).Descendente.Should().Be(descendente));
    }

    private static async Task ElegirOrdenVehiculoFase1(IRenderedComponent<Vehiculos> cut, string campo)
    {
        await CabeceraVehiculoFase1(cut, "Vehículo").QuerySelector("button.col-options-button")!.ClickAsync(new MouseEventArgs());
        await cut.Find(".col-options select").ChangeAsync(new ChangeEventArgs { Value = campo });
    }

}
