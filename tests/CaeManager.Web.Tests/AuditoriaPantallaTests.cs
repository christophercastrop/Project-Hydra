using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Auditoria.Queries;
using CaeManager.Application.Common;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Application.Centros.Commands.RestaurarCentro;
using CaeManager.Application.Clientes.Commands.RestaurarCliente;
using CaeManager.Application.Documentos.Commands.RestaurarDocumento;
using CaeManager.Application.Empresas.Commands.RestaurarEmpresa;
using CaeManager.Application.Trabajadores.Commands.RestaurarTrabajador;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Auditoria;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantalla de Auditoría (Gen 2): cabecera integrable, exportación con el
/// filtro vigente, consulta enviada con sus parámetros, carga vigente frente a
/// respuestas fuera de orden y la columna de acciones.
///
/// <para>
/// <b>Lo que esto SÍ observa:</b> la consulta y los comandos que llegan al
/// mediador —con sus parámetros— y la URL resultante, además del marcado. El
/// doble del mediador APLICA el filtro de la consulta que recibe: uno que lo
/// ignorase dejaría en verde una pantalla que no lo envía.
/// </para>
///
/// <para>
/// <b>Lo que NO observa:</b> que el servidor filtre de verdad ni qué registra
/// <c>AuditoriaInterceptor</c> — eso vive en Application/Infrastructure.
/// </para>
/// </summary>
public class AuditoriaPantallaTests : BunitContext
{
    /// <summary>
    /// La pagina monta AtajosListaTeclado (I-13), que importa
    /// ./js/atajos-lista.js; el recorrido por teclado se prueba aparte.
    /// </summary>
    public AuditoriaPantallaTests() => JSInterop.Mode = JSRuntimeMode.Loose;

    private sealed class MediatorAuditoria : IMediator
    {
        public List<ObtenerAuditoriaQuery> Consultas { get; } = [];
        public List<object> Comandos { get; } = [];
        public List<RegistroAuditoriaListaDto> Filas { get; } = [];
        public Dictionary<string, ApplicationUser> Usuarios { get; } = [];

        /// <summary>Cuentas cuyo nombre no se sirve porque la lectura bajo una Sesión Privilegiada no quedó registrada.</summary>
        public HashSet<Guid> SinLecturaRegistrada { get; } = [];

        /// <summary>Total que declara la respuesta; sin valor, el número de filas que casan.</summary>
        public int? TotalDeclarado { get; set; }

        /// <summary>
        /// Sustituye la respuesta por defecto — p. ej. por una tarea que el
        /// test resuelve cuando quiere, para ordenar respuestas a su antojo.
        /// </summary>
        public Func<ObtenerAuditoriaQuery, Task<ResultadoPaginado<RegistroAuditoriaListaDto>>>? Responder { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            switch (request)
            {
                case ObtenerAuditoriaQuery consulta:
                    Consultas.Add(consulta);
                    return Convertir<TResponse>((Responder ?? ResponderAplicandoFiltro)(consulta));
                case ObtenerNombreCuentaQuery nombre when SinLecturaRegistrada.Contains(nombre.UsuarioId):
                    // Lo que hace RegistroLecturaSesionPrivilegiadaBehavior cuando la lectura privilegiada no queda registrada.
                    throw new LecturaPrivilegiadaNoRegistradaException("test");
                case ObtenerNombreCuentaQuery nombre:
                    return Task.FromResult((TResponse)(object?)(Usuarios.GetValueOrDefault(nombre.UsuarioId.ToString()) is { } usuario
                    ? new NombreCuentaDto(usuario.NombreCompleto, usuario.Email)
                    : null)!);
                case ICommand comando:
                    Comandos.Add(comando);
                    return Task.FromResult((TResponse)(object)Result.Exito());
                default:
                    throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");
            }
        }

        private Task<ResultadoPaginado<RegistroAuditoriaListaDto>> ResponderAplicandoFiltro(ObtenerAuditoriaQuery consulta)
        {
            var casan = Filas.Where(f => consulta.EntidadTipo is null || f.EntidadTipo == consulta.EntidadTipo).ToList();
            return Task.FromResult(new ResultadoPaginado<RegistroAuditoriaListaDto>(
                casan, TotalDeclarado ?? casan.Count, consulta.Pagina, consulta.TamanoPagina));
        }

        private static async Task<TResponse> Convertir<TResponse>(Task<ResultadoPaginado<RegistroAuditoriaListaDto>> tarea) =>
            (TResponse)(object)await tarea;

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>Solo responde a <c>FindByIdAsync</c>, que es lo único que la página pide.</summary>
    private sealed class AlmacenRoles(Dictionary<string, IdentityRole<Guid>> roles) : IRoleStore<IdentityRole<Guid>>
    {
        private static Exception NoPrevisto() => new NotSupportedException("La página solo busca roles por Id.");

        public Task<IdentityRole<Guid>?> FindByIdAsync(string roleId, CancellationToken cancellationToken) =>
            Task.FromResult(roles.GetValueOrDefault(roleId));

        public Task<IdentityResult> CreateAsync(IdentityRole<Guid> role, CancellationToken cancellationToken) => throw NoPrevisto();
        public Task<IdentityResult> DeleteAsync(IdentityRole<Guid> role, CancellationToken cancellationToken) => throw NoPrevisto();
        public Task<IdentityRole<Guid>?> FindByNameAsync(string normalizedRoleName, CancellationToken cancellationToken) => throw NoPrevisto();
        public Task<string?> GetNormalizedRoleNameAsync(IdentityRole<Guid> role, CancellationToken cancellationToken) => throw NoPrevisto();
        public Task<string> GetRoleIdAsync(IdentityRole<Guid> role, CancellationToken cancellationToken) => throw NoPrevisto();
        public Task<string?> GetRoleNameAsync(IdentityRole<Guid> role, CancellationToken cancellationToken) => throw NoPrevisto();
        public Task SetNormalizedRoleNameAsync(IdentityRole<Guid> role, string? normalizedName, CancellationToken cancellationToken) => throw NoPrevisto();
        public Task SetRoleNameAsync(IdentityRole<Guid> role, string? roleName, CancellationToken cancellationToken) => throw NoPrevisto();
        public Task<IdentityResult> UpdateAsync(IdentityRole<Guid> role, CancellationToken cancellationToken) => throw NoPrevisto();
        public void Dispose() { }
    }

    private readonly MediatorAuditoria _mediador = new();
    private Dictionary<string, ApplicationUser> _usuarios => _mediador.Usuarios;
    private readonly Dictionary<string, IdentityRole<Guid>> _roles = [];

    private IRenderedComponent<Features.Auditoria.Pages.Auditoria> Renderizar(string? entidad = null, bool integrada = false)
    {
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<PuertaAccesoDatos>();
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddScoped(_ => new RoleManager<IdentityRole<Guid>>(
            new AlmacenRoles(_roles), null!, null!, null!, null!));

        // [SupplyParameterFromQuery]: se llega navegando, igual que en el producto.
        Navegacion.NavigateTo(entidad is null ? "auditoria" : "auditoria?entidad=" + Uri.EscapeDataString(entidad));

        return Render<Features.Auditoria.Pages.Auditoria>(parametros => parametros
            .Add(p => p.IntegradaEnConfiguracion, integrada));
    }

    private NavigationManager Navegacion => Services.GetRequiredService<NavigationManager>();

    private static RegistroAuditoriaListaDto Fila(
        string entidad, string accion, Guid? usuarioId = null, bool puedeRestaurar = false, bool archivoAnterior = false,
        Guid? entidadId = null, Guid? rolId = null, Guid? actorRealId = null) =>
        new(Guid.NewGuid(), entidad, entidadId ?? Guid.NewGuid(), accion, usuarioId, DateTime.UtcNow, puedeRestaurar, archivoAnterior, rolId, actorRealId);

    private static IElement FilaDe(IRenderedComponent<Features.Auditoria.Pages.Auditoria> cut, string entidad) =>
        cut.FindAll("table.tabla-datos tbody tr").Single(tr => tr.QuerySelectorAll("td")[1].TextContent == entidad);

    private static IElement Boton(IRenderedComponent<Features.Auditoria.Pages.Auditoria> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim().Contains(texto, StringComparison.Ordinal));

    [Fact]
    public void Con_ruta_propia_el_titulo_es_h1_con_la_entradilla_de_la_pantalla()
    {
        var cut = Renderizar();

        cut.Find(".contenedor-pagina header.cabecera-pagina h1").TextContent.Should().Be("Auditoría");
        cut.Find(".cabecera-pagina-descripcion").TextContent.Should().Contain("quién lo hizo y cuándo");
    }

    [Fact]
    public void Embebida_en_Configuracion_el_titulo_es_h2_y_no_hay_ningun_h1()
    {
        var cut = Renderizar(integrada: true);

        cut.Find(".contenido-panel-configuracion h2.titulo-panel-configuracion").TextContent.Should().Be("Auditoría");
        cut.FindAll("h1").Should().BeEmpty("el hub de Configuración ya pone el h1 de la página");
    }

    [Fact]
    public void La_exportacion_esta_en_la_cabecera_y_arrastra_el_filtro_de_la_url()
    {
        using var reloj = RelojDePrueba.FijarEn(DateTimeOffset.UtcNow);
        var cut = Renderizar(entidad: "Documento");

        cut.Find(".cabecera-pagina .acciones-cabecera a.enlace-exportar").GetAttribute("href")
            .Should().Be($"/auditoria/exportar.xlsx?entidad=Documento&desde={DesdeTextoPorDefecto}");
    }

    private static string DesdeTextoPorDefecto =>
        RangoFechasAuditoria.DesdePorDefecto().ToString(RangoFechasAuditoria.FormatoFecha);

    private static DateTime? DesdeUtcPorDefecto => RangoFechasAuditoria.DesdeUtc(RangoFechasAuditoria.DesdePorDefecto());

    /// <summary>M-21: la tabla está particionada por fecha; la pantalla no puede consultarla sin cota inferior por defecto.</summary>
    [Fact]
    public void La_carga_inicial_acota_a_los_ultimos_90_dias_y_lo_muestra_en_un_campo_editable()
    {
        using var reloj = RelojDePrueba.FijarEn(DateTimeOffset.UtcNow);
        var cut = Renderizar();

        _mediador.Consultas[^1].DesdeUtc.Should().Be(DesdeUtcPorDefecto);
        _mediador.Consultas[^1].HastaUtc.Should().BeNull("«Hasta» vacío es «hasta ahora»: lo de hoy nunca queda fuera");
        var campos = cut.FindAll("input[data-campo-fecha]");
        campos.Should().HaveCount(2);
        campos[0].GetAttribute("value").Should().Be(DiaDeNegocio.Hoy().AddDays(-90).ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture));
        campos[1].GetAttribute("value").Should().BeNullOrEmpty();
        DesdeTextoPorDefecto.Should().Be(DiaDeNegocio.Hoy().AddDays(-90).ToString("yyyy-MM-dd"));
    }

    /// <summary>
    /// Los campos de fecha son <c>CampoTexto</c>, que rebota la escritura con un <c>Task.Delay</c> real de 300 ms antes de avisar
    /// a la página. Se espera a que termine el propio manejador (<c>InputAsync</c>), no a un sondeo con plazo: con
    /// <c>Input()</c> + <c>WaitForAssertion</c> (1 s por defecto) el plazo tenía que cubrir el rebote más la vuelta de su
    /// continuación por el pool de hilos, y con el pool saturado en CI no la cubría (#1949, #2029).
    /// </summary>
    private static Task CambiarFechaAsync(IRenderedComponent<Features.Auditoria.Pages.Auditoria> cut, int campo, string valor) =>
        cut.FindAll("input[data-campo-fecha]")[campo].InputAsync(new ChangeEventArgs { Value = valor });

    [Fact]
    public async Task Cambiar_las_fechas_recarga_desde_la_pagina_1_y_el_enlace_de_exportar_las_lleva()
    {
        var cut = Renderizar();

        await CambiarFechaAsync(cut, 0, "2026-01-15");
        _mediador.Consultas[^1].DesdeUtc.Should().Be(RangoFechasAuditoria.DesdeUtc(new DateOnly(2026, 1, 15)));
        await CambiarFechaAsync(cut, 1, "2026-02-20");
        _mediador.Consultas[^1].HastaUtc.Should().Be(RangoFechasAuditoria.HastaUtcExclusivo(new DateOnly(2026, 2, 20)));

        _mediador.Consultas[^1].Pagina.Should().Be(1);
        cut.Find("a.enlace-exportar").GetAttribute("href")
            .Should().Be("/auditoria/exportar.xlsx?desde=2026-01-15&hasta=2026-02-20");
    }

    // Lo que no es una fecha entera llega a la página como «» (nunca «1/2/26» leído como 01/02/2026), y salir otra vez del
    // campo con el mismo texto no vuelve a recargar la lista.
    [Theory]
    [InlineData("1/2/26")]
    [InlineData("31/02/2026")]
    public async Task Una_fecha_no_valida_consulta_sin_esa_cota_y_salir_otra_vez_no_recarga(string tecleado)
    {
        var cut = Renderizar();
        var campo = () => cut.FindAll("input[data-campo-fecha]")[0];

        await campo().InputAsync(new ChangeEventArgs { Value = tecleado });
        await campo().BlurAsync(new FocusEventArgs());
        var consultas = _mediador.Consultas.Count;
        _mediador.Consultas[^1].DesdeUtc.Should().BeNull("el campo entrega «»: «Desde» queda sin cota");
        cut.Find(".campo-mensaje-error").TextContent.Should().Contain("dd/mm/aaaa");

        await campo().BlurAsync(new FocusEventArgs());
        await campo().BlurAsync(new FocusEventArgs());

        _mediador.Consultas.Should().HaveCount(consultas, "el valor no cambió: no hay nada que recargar");
    }

    [Fact]
    public async Task Vaciar_desde_consulta_todo_el_historial_y_lo_avisa()
    {
        var cut = Renderizar();
        cut.Markup.Should().NotContain("todo el historial");

        await CambiarFechaAsync(cut, 0, "");

        _mediador.Consultas[^1].DesdeUtc.Should().BeNull();
        cut.Markup.Should().Contain("Sin fecha de inicio: se consulta todo el historial");
        cut.Find("a.enlace-exportar").GetAttribute("href").Should().Be("/auditoria/exportar.xlsx");
    }

    [Fact]
    public async Task Cambiar_el_filtro_consulta_ese_tipo_desde_la_pagina_1_y_lo_lleva_a_la_url()
    {
        using var reloj = RelojDePrueba.FijarEn(DateTimeOffset.UtcNow);
        _mediador.Filas.AddRange([Fila("Trabajador", "Creado"), Fila("Documento", "Creado")]);
        _mediador.TotalDeclarado = 45;
        var cut = Renderizar();

        await Boton(cut, "Siguiente").ClickAsync(new MouseEventArgs());
        _mediador.Consultas[^1].Pagina.Should().Be(2, "es el punto de partida: el filtro debe devolver a la página 1");

        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "Trabajador" });

        _mediador.Consultas[^1].Should().Be(new ObtenerAuditoriaQuery("Trabajador", UsuarioId: null, Pagina: 1, TamanoPagina: 30, DesdeUtc: DesdeUtcPorDefecto));
        Navegacion.Uri.Should().Contain("entidad=Trabajador");
        cut.FindAll("table.tabla-datos tbody tr").Should().ContainSingle()
            .Which.TextContent.Should().Contain("Trabajador");
    }

    [Fact]
    public async Task Paginar_pide_la_pagina_siguiente_sin_perder_el_filtro()
    {
        using var reloj = RelojDePrueba.FijarEn(DateTimeOffset.UtcNow);
        _mediador.Filas.Add(Fila("Documento", "Creado"));
        _mediador.TotalDeclarado = 45;
        var cut = Renderizar(entidad: "Documento");

        await Boton(cut, "Siguiente").ClickAsync(new MouseEventArgs());

        _mediador.Consultas[^1].Should().Be(new ObtenerAuditoriaQuery("Documento", UsuarioId: null, Pagina: 2, TamanoPagina: 30, DesdeUtc: DesdeUtcPorDefecto));
    }

    /// <summary>
    /// La carga inicial (sin filtro) sigue en vuelo cuando se filtra por
    /// «Documento»; la respuesta nueva llega primero y la vieja después. Si la
    /// vieja se pintara, la tabla enseñaría filas de «Trabajador» bajo un
    /// desplegable y un enlace de exportar que dicen «Documento».
    ///
    /// <para>
    /// Cada respuesta se resuelve DENTRO del dispatcher del renderer: la
    /// continuación de la página corre en línea y, al volver el
    /// <c>InvokeAsync</c>, ya ha escrito (o descartado) su estado — es la
    /// barrera que evita un verde vacío en la aserción de ausencia.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Una_respuesta_tardia_de_la_carga_anterior_no_pisa_la_del_filtro_vigente()
    {
        var pendientes = new List<TaskCompletionSource<ResultadoPaginado<RegistroAuditoriaListaDto>>>();
        _mediador.Responder = _ =>
        {
            var pendiente = new TaskCompletionSource<ResultadoPaginado<RegistroAuditoriaListaDto>>();
            pendientes.Add(pendiente);
            return pendiente.Task;
        };
        var cut = Renderizar();
        pendientes.Should().HaveCount(1, "la carga inicial queda en vuelo");

        var cambio = cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "Documento" });
        pendientes.Should().HaveCount(2);
        _mediador.Consultas[^1].EntidadTipo.Should().Be("Documento");

        await cut.InvokeAsync(() => pendientes[1].SetResult(
            new ResultadoPaginado<RegistroAuditoriaListaDto>([Fila("Documento", "Creado")], 1, 1, 30)));
        await cambio;
        await cut.InvokeAsync(() => pendientes[0].SetResult(
            new ResultadoPaginado<RegistroAuditoriaListaDto>([Fila("Trabajador", "Eliminado")], 1, 1, 30)));

        var filas = cut.FindAll("table.tabla-datos tbody tr");
        filas.Should().ContainSingle("solo cuenta la respuesta de la carga vigente");
        filas[0].TextContent.Should().Contain("Documento").And.NotContain("Trabajador");
        cut.FindAll(".estado-vacio").Should().BeEmpty();
    }

    [Fact]
    public async Task Quitar_el_filtro_limpia_tambien_la_url_y_vuelve_a_consultar_sin_filtro()
    {
        var cut = Renderizar(entidad: "Documento");
        Navegacion.Uri.Should().Contain("entidad=Documento", "es el punto de partida");

        await Boton(cut, "Quitar el filtro").ClickAsync(new MouseEventArgs());

        Navegacion.Uri.Should().NotContain("entidad=");
        _mediador.Consultas[^1].EntidadTipo.Should().BeNull();
    }

    [Fact]
    public void La_columna_de_acciones_explica_la_baja_logica_y_nunca_ofrece_dos_acciones()
    {
        _mediador.Filas.AddRange([
            Fila("Trabajador", "Modificado", puedeRestaurar: true),
            Fila("Documento", "Modificado", puedeRestaurar: true, archivoAnterior: true),
            Fila("Empresa", "Modificado"),
            Fila("Cliente", "Creado")]);
        var cut = Renderizar();

        cut.FindAll("table.tabla-datos thead th")[^1].TextContent.Should().Be("Acciones");

        var baja = FilaDe(cut, "Trabajador");
        baja.QuerySelector(".detalle-baja-logica")!.TextContent.Should().Contain("baja lógica en este cambio",
            "el rótulo describe el cambio registrado, no el estado actual de la entidad, que puede haberse restaurado");
        baja.QuerySelectorAll("button").Should().ContainSingle().Which.TextContent.Should().Contain("Restaurar");

        var conArchivo = FilaDe(cut, "Documento");
        conArchivo.QuerySelector("a")!.TextContent.Should().Be("Ver archivo anterior");
        conArchivo.QuerySelectorAll("button").Should().BeEmpty("si hay archivo anterior, nunca aparece Restaurar");

        var modificacion = FilaDe(cut, "Empresa");
        modificacion.QuerySelector(".detalle-baja-logica").Should().BeNull("un Modificado sin baja lógica no es una baja");
        modificacion.QuerySelectorAll("td")[^1].TextContent.Trim().Should().Be("—");
        FilaDe(cut, "Cliente").QuerySelector(".detalle-baja-logica").Should().BeNull();
    }

    /// <summary>
    /// Las cinco entidades restaurables, cada una con SU comando: con una sola
    /// fila de prueba, intercambiar dos ramas del <c>switch</c> quedaba en verde.
    /// </summary>
    [Theory]
    [InlineData("Cliente")]
    [InlineData("Empresa")]
    [InlineData("Centro")]
    [InlineData("Trabajador")]
    [InlineData("Documento")]
    public async Task Restaurar_envia_el_comando_de_su_entidad_y_recarga_la_lista(string entidad)
    {
        var baja = Fila(entidad, "Modificado", puedeRestaurar: true);
        _mediador.Filas.Add(baja);
        var cut = Renderizar();
        _mediador.Consultas.Should().HaveCount(1);

        await Boton(cut, "Restaurar").ClickAsync(new MouseEventArgs());

        object esperado = entidad switch
        {
            "Cliente" => new RestaurarClienteCommand(baja.EntidadId),
            "Empresa" => new RestaurarEmpresaCommand(baja.EntidadId),
            "Centro" => new RestaurarCentroCommand(baja.EntidadId),
            "Trabajador" => new RestaurarTrabajadorCommand(baja.EntidadId),
            "Documento" => new RestaurarDocumentoCommand(baja.EntidadId),
            _ => throw new ArgumentOutOfRangeException(nameof(entidad))
        };
        _mediador.Comandos.Should().ContainSingle().Which.Should().Be(esperado);
        _mediador.Consultas.Should().HaveCount(2, "tras restaurar se recarga la página vigente");
        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Mensaje;
        aviso.Contains("hay que volver a asignarlo").Should().Be(entidad == "Trabajador");
    }

    /// <summary>
    /// Volver atrás en el navegador cambia la URL sin pasar por los manejadores
    /// de la página. Antes solo se re-sincronizaba el filtro: el desplegable y
    /// el enlace de exportar decían «Todas» mientras la tabla seguía enseñando
    /// las filas de Documento.
    /// </summary>
    [Fact]
    public async Task Volver_atras_a_otra_url_recarga_la_tabla_con_el_filtro_de_esa_url()
    {
        using var reloj = RelojDePrueba.FijarEn(DateTimeOffset.UtcNow);
        _mediador.Filas.AddRange([Fila("Documento", "Creado"), Fila("Trabajador", "Creado")]);
        var cut = Renderizar(entidad: "Documento");
        cut.FindAll("table.tabla-datos tbody tr").Should().ContainSingle("es el punto de partida: solo Documento");

        await cut.InvokeAsync(() => Navegacion.NavigateTo("auditoria"));

        cut.WaitForAssertion(() => cut.FindAll("table.tabla-datos tbody tr").Should().HaveCount(2,
            "la tabla tiene que enseñar lo mismo que dicen la URL, el desplegable y el enlace de exportar"));
        _mediador.Consultas[^1].EntidadTipo.Should().BeNull();
        cut.Find("a.enlace-exportar").GetAttribute("href").Should().Be($"/auditoria/exportar.xlsx?desde={DesdeTextoPorDefecto}");
    }

    /// <summary>
    /// El otro lado del arreglo: un cambio que inicia la propia página ya lo
    /// recarga su manejador (P1-18). Cuando la URL nueva vuelve a la página, el
    /// filtro ya coincide y no puede salir una segunda consulta.
    /// </summary>
    [Fact]
    public async Task Cambiar_el_filtro_desde_la_pagina_hace_una_sola_carga()
    {
        var cut = Renderizar();
        _mediador.Consultas.Should().HaveCount(1, "la carga inicial es una sola");

        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "Documento" });

        _mediador.Consultas.Should().HaveCount(2, "el manejador recarga una vez y la URL que escribe no provoca otra");
    }

    [Fact]
    public void Un_filtro_de_la_url_fuera_del_desplegable_se_ofrece_seleccionado()
    {
        var cut = Renderizar(entidad: "LineaWhatsApp");

        cut.FindAll("select option[value='LineaWhatsApp']").Should().ContainSingle();
        cut.Find("select").GetAttribute("value").Should().Be("LineaWhatsApp");
        _mediador.Consultas[^1].EntidadTipo.Should().Be("LineaWhatsApp");
    }

    [Fact]
    public void Un_filtro_de_las_entidades_principales_no_se_duplica_en_el_desplegable()
    {
        var cut = Renderizar(entidad: "Documento");

        cut.FindAll("select option[value='Documento']").Should().ContainSingle();
    }

    [Fact]
    public void El_autor_se_resuelve_por_identity_y_el_que_ya_no_existe_se_atenua()
    {
        var conocido = Guid.NewGuid();
        var desaparecido = Guid.NewGuid();
        _usuarios[conocido.ToString()] = new ApplicationUser { Id = conocido, NombreCompleto = "Marta Ruiz" };
        _mediador.Filas.AddRange([
            Fila("Trabajador", "Creado", usuarioId: conocido),
            Fila("Empresa", "Creado", usuarioId: desaparecido),
            Fila("Centro", "Creado", usuarioId: null)]);
        var cut = Renderizar();

        var celdaConocido = FilaDe(cut, "Trabajador").QuerySelectorAll("td")[3];
        celdaConocido.TextContent.Should().Be("Marta Ruiz");
        celdaConocido.QuerySelector(".usuario-no-resuelto").Should().BeNull();

        var celdaDesaparecido = FilaDe(cut, "Empresa").QuerySelectorAll("td")[3];
        celdaDesaparecido.TextContent.Should().Be("(usuario eliminado)");
        celdaDesaparecido.QuerySelector(".usuario-no-resuelto").Should().NotBeNull();

        FilaDe(cut, "Centro").QuerySelectorAll("td")[3].TextContent.Should().Be("Sistema");
    }

    /// <summary>
    /// Hallazgo de Codex antes de abrir la PR que introdujo la auditoría de
    /// Identity: sin esto, una fila "RolDeUsuario / Creado" no decía a quién
    /// se le concedió el rol — el registro era correcto en base de datos,
    /// pero la pantalla no podía responder el caso que existe para responder
    /// ("quién hizo Administrador a quién").
    /// </summary>
    [Fact]
    public void La_cuenta_afectada_se_resuelve_para_Usuario_y_RolDeUsuario()
    {
        var afectado = Guid.NewGuid();
        var autor = Guid.NewGuid();
        _usuarios[afectado.ToString()] = new ApplicationUser { Id = afectado, NombreCompleto = "Juan Pérez" };
        _mediador.Filas.AddRange([
            Fila("RolDeUsuario", "Creado", usuarioId: autor, entidadId: afectado),
            Fila("Usuario", "Modificado", usuarioId: autor, entidadId: afectado)]);
        var cut = Renderizar();

        foreach (var entidad in new[] { "Rol de usuario", "Cuenta de usuario" })
        {
            var celda = cut.FindAll("table.tabla-datos tbody tr")
                .Single(tr => tr.QuerySelectorAll("td")[1].TextContent.StartsWith(entidad, StringComparison.Ordinal))
                .QuerySelectorAll("td")[1];

            celda.TextContent.Should().Be($"{entidad} — Juan Pérez");
            celda.QuerySelector(".detalle-entidad-auditoria").Should().NotBeNull();
        }
    }

    /// <summary>
    /// Control negativo del test anterior: el resto de entidades no lleva la
    /// cuenta afectada — no la necesitan (no hay ambigüedad de "a quién") y
    /// EntidadId no es un Id de ApplicationUser para ellas.
    /// </summary>
    [Fact]
    public void Las_demas_entidades_no_muestran_ninguna_cuenta_afectada()
    {
        _mediador.Filas.Add(Fila("Trabajador", "Creado", usuarioId: Guid.NewGuid()));
        var cut = Renderizar();

        var celda = FilaDe(cut, "Trabajador").QuerySelectorAll("td")[1];
        celda.TextContent.Should().Be("Trabajador");
        celda.QuerySelector(".detalle-entidad-auditoria").Should().BeNull();
    }

    /// <summary>
    /// Hallazgo P1 de Codex, 4ª ronda: la cuenta afectada por sí sola no
    /// distinguía una concesión de Administrador de una de Consulta —
    /// <c>RolId</c> ya llega resuelto desde <c>ObtenerAuditoriaQueryHandler</c>
    /// (ver <c>ExtraerRolId</c>); aquí se comprueba que la pantalla lo resuelve
    /// a nombre por <c>RoleManager</c> y lo muestra junto a la cuenta.
    /// </summary>
    [Fact]
    public void El_rol_concedido_o_revocado_se_resuelve_y_se_muestra_junto_a_la_cuenta()
    {
        var afectado = Guid.NewGuid();
        var rolAdministrador = Guid.NewGuid();
        var rolDesaparecido = Guid.NewGuid();
        _usuarios[afectado.ToString()] = new ApplicationUser { Id = afectado, NombreCompleto = "Juan Pérez" };
        _roles[rolAdministrador.ToString()] = new IdentityRole<Guid> { Id = rolAdministrador, Name = Roles.Administrador };
        _mediador.Filas.AddRange([
            Fila("RolDeUsuario", "Creado", entidadId: afectado, rolId: rolAdministrador),
            Fila("RolDeUsuario", "Eliminado", entidadId: afectado, rolId: rolDesaparecido)]);
        var cut = Renderizar();

        var filas = cut.FindAll("table.tabla-datos tbody tr");
        filas[0].QuerySelectorAll("td")[1].TextContent.Should().Be("Rol de usuario — Juan Pérez (Administrador)",
            "el nombre visible en español, no el código interno del rol");
        filas[1].QuerySelectorAll("td")[1].TextContent.Should().Be("Rol de usuario — Juan Pérez (rol eliminado)",
            "guarda defensiva: los 6 roles del sistema son fijos, pero un RolId que ya no exista no debe romper la fila");
    }

    // ------------------------------------------------ valores internos que no salen en crudo

    /// <summary>
    /// El EntidadTipo (nombre de la clase del dominio) y la acción registrada son identificadores internos: la
    /// tabla enseña su texto en español y nunca el identificador.
    /// </summary>
    [Fact]
    public void El_tipo_de_entidad_y_la_accion_se_muestran_con_su_texto_y_no_con_el_nombre_crudo()
    {
        _mediador.Filas.AddRange([
            Fila("TipoDocumento", RegistroAuditoria.AccionAccesoDatoSensible),
            Fila("CredencialAccesoEmpresa", RegistroAuditoria.AccionCambioDeContexto),
            Fila("Vehiculo", "Modificado")]);
        var cut = Renderizar();

        var filas = cut.FindAll("table.tabla-datos tbody tr");
        filas[0].QuerySelectorAll("td")[1].TextContent.Should().Be("Tipo de documento");
        filas[0].QuerySelectorAll("td")[2].TextContent.Should().Contain("Acceso a un dato sensible").And.NotContain("AccesoDatoSensible");
        filas[1].QuerySelectorAll("td")[1].TextContent.Should().Be("Credencial de acceso de una empresa");
        filas[1].QuerySelectorAll("td")[2].TextContent.Should().Contain("Cambio de contexto de trabajo").And.NotContain("CambioDeContexto");
        filas[2].QuerySelectorAll("td")[1].TextContent.Should().Be("Vehículo");
    }

    /// <summary>
    /// El interceptor registra el nombre de CUALQUIER entidad: uno sin texto sale con un rótulo genérico, en la
    /// tabla y en la opción que ofrece un <c>?entidad=</c> de la URL; el valor de la opción (lo que filtra) no cambia.
    /// </summary>
    [Fact]
    public void Un_tipo_o_una_accion_sin_texto_salen_con_un_rotulo_generico_y_no_con_el_identificador()
    {
        _mediador.Filas.Add(Fila("LineaWhatsApp", "AccionQueNoExiste"));
        var cut = Renderizar(entidad: "LineaWhatsApp");

        var celdas = cut.Find("table.tabla-datos tbody tr").QuerySelectorAll("td");
        celdas[1].TextContent.Should().Be("Otro tipo de registro");
        celdas[2].TextContent.Should().Contain("Otra acción").And.NotContain("AccionQueNoExiste");
        var opcion = cut.Find("select option[value='LineaWhatsApp']");
        opcion.TextContent.Should().Be("Otro tipo de registro");
        cut.Markup.Should().NotContain(">LineaWhatsApp<", "el identificador interno no es un texto para la persona");
    }

    [Fact]
    public void Ninguna_opcion_del_desplegable_de_tipo_de_entidad_es_un_nombre_de_clase_en_crudo()
    {
        var cut = Renderizar();

        var textos = cut.FindAll("select option").Select(o => o.TextContent).ToList();
        textos.Should().NotBeEmpty();
        textos.Should().OnlyContain(t => !System.Text.RegularExpressions.Regex.IsMatch(t, "^[A-Z][a-z0-9]+([A-Z][a-z0-9]+)+$"),
            "un identificador en PascalCase (TipoDocumento, RolDeUsuario…) no es un texto para la persona");
    }

    /// <summary>
    /// Todo tipo de entidad que la pantalla ofrece o que sabe restaurar, y toda acción que el dominio declara, tiene
    /// su texto. Una constante nueva sin texto rompe aquí y no sale en la pantalla como rótulo genérico sin que
    /// nadie lo decida. La paridad es-ES / ca-ES la fija <c>LocalizacionRecursosYRegistroTests</c>.
    /// </summary>
    [Fact]
    public void Cada_tipo_de_entidad_y_cada_accion_del_dominio_tienen_su_texto()
    {
        Services.AddLocalization();
        var textos = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<Features.Auditoria.Recursos.TextosAuditoria>>();

        var tiposDelDesplegable = (string[])typeof(Features.Auditoria.Pages.Auditoria)
            .GetField("TiposEntidad", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var delAccesoFisico = (string[])typeof(Features.Auditoria.Pages.Auditoria)
            .GetField("TiposAccesoFisico", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        delAccesoFisico.Should().HaveCount(3, "la reflexión tiene que ver el grupo de acceso físico del desplegable");
        var restaurables = new[] { "Vehiculo", "Proyecto", "Gestion" };
        var acciones = typeof(RegistroAuditoria).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.IsLiteral && f.Name.StartsWith("Accion", StringComparison.Ordinal))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Concat(["Creado", "Modificado", "Eliminado"])
            .ToList();
        acciones.Count.Should().BeGreaterThan(20, "la reflexión tiene que ver las constantes de acción del dominio");

        var sinTexto = tiposDelDesplegable.Concat(delAccesoFisico).Concat(restaurables).Select(t => "Entidad_" + t)
            .Concat(acciones.Select(a => "Accion_" + a))
            .Where(clave => textos[clave].ResourceNotFound)
            .ToList();

        sinTexto.Should().BeEmpty("cada identificador que sale en la tabla necesita su texto en TextosAuditoria");
    }

    // ------------------------------------------------ atajos de lista (I-13)

    private static Task Atajo(IRenderedComponent<Features.Auditoria.Pages.Auditoria> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo(tecla));

    private static List<string> EntidadesEnfocadas(IRenderedComponent<Features.Auditoria.Pages.Auditoria> cut) =>
        cut.FindAll("table.tabla-datos tbody tr.fila-enfocada")
            .Select(tr => tr.QuerySelectorAll("td")[1].TextContent).ToList();

    /// <summary>
    /// I-13: el registro de auditoría nunca tuvo recorrido por teclado. "j" y
    /// "k" recorren la página visible, con tope en las dos puntas.
    /// </summary>
    [Fact]
    public async Task j_y_k_recorren_el_registro_de_auditoria()
    {
        _mediador.Filas.AddRange([Fila("Trabajador", "Creado"), Fila("Documento", "Creado")]);
        var cut = Renderizar();

        EntidadesEnfocadas(cut).Should().BeEmpty();

        await Atajo(cut, "j");
        EntidadesEnfocadas(cut).Should().Equal(["Trabajador"]);

        await Atajo(cut, "j");
        EntidadesEnfocadas(cut).Should().Equal(["Documento"]);

        await Atajo(cut, "j");
        EntidadesEnfocadas(cut).Should().Equal(["Documento"], "la última fila es el tope");

        await Atajo(cut, "k");
        EntidadesEnfocadas(cut).Should().Equal(["Trabajador"]);

        await Atajo(cut, "k");
        EntidadesEnfocadas(cut).Should().Equal(["Trabajador"], "la primera fila es el otro tope");
    }

    /// <summary>
    /// Hueco declarado: aquí NO hay "Enter" ni "x". La mitad de las filas no
    /// tiene acción y la otra ofrece "Restaurar", que deshace una baja lógica:
    /// atar "Enter" a eso convertiría la tecla de abrir en una de revertir
    /// datos. El test fija que ninguna de las dos hace nada.
    /// </summary>
    [Theory]
    [InlineData("Enter")]
    [InlineData("x")]
    public async Task Ni_Enter_ni_x_hacen_nada_en_auditoria(string tecla)
    {
        _mediador.Filas.AddRange([Fila("Trabajador", "Eliminado", puedeRestaurar: true), Fila("Documento", "Creado")]);
        var cut = Renderizar();
        await Atajo(cut, "j");
        var enviadasAntes = _mediador.Consultas.Count;

        await Atajo(cut, tecla);

        EntidadesEnfocadas(cut).Should().Equal(["Trabajador"], "el foco no se mueve");
        _mediador.Consultas.Count.Should().Be(enviadasAntes, "no se envía ninguna petición: ni restaurar, ni nada");
    }

    // ---- Control de acceso físico (O0-1): acciones propias, entidades con rótulo, filtro y Actor real separado ----

    private static IReadOnlyList<IElement> FilasDeLaTabla(IRenderedComponent<Features.Auditoria.Pages.Auditoria> cut) =>
        cut.FindAll("table.tabla-datos tbody tr");

    /// <summary>
    /// Cada acción nueva sale con su rótulo, no con el nombre interno del registro. Las seis son las que el backend deja
    /// en la auditoría (credencial: emitir, regenerar, revocar; portería: entrada y salida; comprobación en el Centro).
    /// </summary>
    [Theory]
    [InlineData("CredencialAcceso", "CredencialEmitida", "Credencial de acceso", "Credencial emitida")]
    [InlineData("CredencialAcceso", "CredencialRegenerada", "Credencial de acceso", "Credencial regenerada")]
    [InlineData("CredencialAcceso", "CredencialRevocada", "Credencial de acceso", "Credencial revocada")]
    [InlineData("RegistroAcceso", "EntradaRegistrada", "Registro de acceso", "Entrada registrada")]
    [InlineData("RegistroAcceso", "SalidaRegistrada", "Registro de acceso", "Salida registrada")]
    [InlineData("ComprobacionCredencialAcceso", "CredencialComprobada", "Comprobación de una credencial de acceso", "Credencial comprobada")]
    public void Las_acciones_de_acceso_fisico_salen_con_su_rotulo_y_sin_jerga_interna(
        string entidad, string accion, string rotuloEntidad, string rotuloAccion)
    {
        _mediador.Filas.Add(Fila(entidad, accion, usuarioId: Guid.NewGuid()));
        var cut = Renderizar();

        var celdas = FilasDeLaTabla(cut).Should().ContainSingle().Which.QuerySelectorAll("td");
        celdas[1].TextContent.Trim().Should().Be(rotuloEntidad);
        celdas[2].TextContent.Trim().Should().Be(rotuloAccion);
        celdas[2].QuerySelector("[data-pieza='pastilla']").Should().NotBeNull("la acción sigue en su insignia");
        FilasDeLaTabla(cut)[0].TextContent.Should().NotContain(entidad).And.NotContain(accion);
    }

    /// <summary>
    /// Los rótulos del acceso físico no se cuelan en el resto de filas: una entidad y una acción ajenas conservan su
    /// propio texto, no el de una credencial ni el de un registro de acceso.
    /// </summary>
    [Fact]
    public void Una_accion_o_entidad_ajena_al_acceso_fisico_conserva_su_propio_rotulo()
    {
        _mediador.Filas.Add(Fila("Trabajador", "Modificado"));
        var cut = Renderizar();

        var celdas = FilasDeLaTabla(cut).Single().QuerySelectorAll("td");
        celdas[1].TextContent.Trim().Should().Be("Trabajador");
        celdas[2].TextContent.Trim().Should().Be("Modificado");
    }

    [Fact]
    public async Task El_filtro_ofrece_las_tres_entidades_de_acceso_fisico_con_rotulo_y_filtra_por_el_tipo_guardado()
    {
        _mediador.Filas.AddRange([
            Fila("CredencialAcceso", "CredencialEmitida"), Fila("RegistroAcceso", "EntradaRegistrada"),
            Fila("ComprobacionCredencialAcceso", "CredencialComprobada")]);
        var cut = Renderizar();

        var grupo = cut.FindAll("select optgroup").Single(g => g.GetAttribute("label") == "Acceso físico");
        grupo.QuerySelectorAll("option").Select(o => (o.GetAttribute("value"), o.TextContent.Trim())).Should().Equal(
            ("CredencialAcceso", "Credencial de acceso"),
            ("RegistroAcceso", "Registro de acceso"),
            ("ComprobacionCredencialAcceso", "Comprobación de una credencial de acceso"));

        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "RegistroAcceso" });

        _mediador.Consultas[^1].EntidadTipo.Should().Be("RegistroAcceso");
        Navegacion.Uri.Should().Contain("entidad=RegistroAcceso");
        FilasDeLaTabla(cut).Should().ContainSingle().Which.TextContent.Should().Contain("Entrada registrada");
    }

    [Fact]
    public void Un_filtro_de_acceso_fisico_que_llega_por_la_url_no_se_duplica_en_el_desplegable()
    {
        var cut = Renderizar(entidad: "CredencialAcceso");

        cut.FindAll("select option[value='CredencialAcceso']").Should().ContainSingle();
        _mediador.Consultas[^1].EntidadTipo.Should().Be("CredencialAcceso");
    }

    [Fact]
    public void Con_un_Usuario_simulado_la_fila_nombra_al_Actor_real_aparte_y_no_atribuye_la_accion_solo_al_simulado()
    {
        var simulado = Guid.NewGuid();
        var real = Guid.NewGuid();
        _usuarios[simulado.ToString()] = new ApplicationUser { Id = simulado, NombreCompleto = "Marta Ruiz" };
        _usuarios[real.ToString()] = new ApplicationUser { Id = real, NombreCompleto = "Pablo Soto" };
        _mediador.Filas.Add(Fila("RegistroAcceso", "EntradaRegistrada", usuarioId: simulado, actorRealId: real));
        var cut = Renderizar();

        var celda = FilasDeLaTabla(cut).Single().QuerySelectorAll("td")[3];
        var lineas = celda.QuerySelectorAll(".actor-auditoria").Select(l => l.TextContent.Trim()).ToList();
        lineas.Should().HaveCount(2, "una línea por persona");
        lineas[0].Should().StartWith("Usuario simulado").And.EndWith("Marta Ruiz").And.NotContain("Pablo Soto");
        lineas[1].Should().StartWith("Actor real").And.EndWith("Pablo Soto").And.NotContain("Marta Ruiz");
    }

    [Fact]
    public void Sin_impersonacion_la_celda_de_usuario_no_cambia_ni_repite_al_actor()
    {
        var persona = Guid.NewGuid();
        _usuarios[persona.ToString()] = new ApplicationUser { Id = persona, NombreCompleto = "Marta Ruiz" };
        _mediador.Filas.AddRange([
            Fila("Trabajador", "Creado", usuarioId: persona, actorRealId: persona),
            Fila("Empresa", "Creado", usuarioId: persona, actorRealId: null)]);
        var cut = Renderizar();

        foreach (var entidad in new[] { "Trabajador", "Empresa" })
        {
            var celda = FilaDe(cut, entidad).QuerySelectorAll("td")[3];
            celda.TextContent.Should().Be("Marta Ruiz");
            celda.TextContent.Should().NotContain("Actor real").And.NotContain("Usuario simulado");
        }
    }

    [Fact]
    public void Un_Actor_real_que_Identity_no_resuelve_no_se_disfraza_de_usuario_eliminado()
    {
        var simulado = Guid.NewGuid();
        _usuarios[simulado.ToString()] = new ApplicationUser { Id = simulado, NombreCompleto = "Marta Ruiz" };
        _mediador.Filas.Add(Fila("CredencialAcceso", "CredencialRevocada", usuarioId: simulado, actorRealId: Guid.NewGuid()));
        var cut = Renderizar();

        var celda = FilasDeLaTabla(cut).Single().QuerySelectorAll("td")[3];
        celda.TextContent.Should().Contain("Marta Ruiz").And.Contain("Nombre no disponible");
        celda.TextContent.Should().NotContain("(usuario eliminado)");
    }

    [Fact]
    public void Un_nombre_cuya_lectura_privilegiada_no_quedo_registrada_sale_como_no_disponible_sin_tumbar_la_pagina()
    {
        var simulado = Guid.NewGuid();
        var actorReal = Guid.NewGuid();
        var otro = Guid.NewGuid();
        _usuarios[simulado.ToString()] = new ApplicationUser { Id = simulado, NombreCompleto = "Marta Ruiz" };
        _usuarios[otro.ToString()] = new ApplicationUser { Id = otro, NombreCompleto = "Pablo Soto" };
        _mediador.SinLecturaRegistrada.Add(actorReal);
        _mediador.Filas.AddRange([
            Fila("RegistroAcceso", "EntradaRegistrada", usuarioId: simulado, actorRealId: actorReal),
            Fila("Empresa", "Creado", usuarioId: otro, actorRealId: otro)]);
        var cut = Renderizar();

        cut.Markup.Should().NotContain("No pudimos cargar la auditoría", "un nombre sin servir no tumba la pantalla entera");
        FilasDeLaTabla(cut).Should().HaveCount(2);
        var celdaImpersonada = FilaDe(cut, "Registro de acceso").QuerySelectorAll("td")[3];
        celdaImpersonada.TextContent.Should().Contain("Marta Ruiz").And.Contain("Actor real").And.Contain("Nombre no disponible");
        celdaImpersonada.TextContent.Should().NotContain("(usuario eliminado)");
        FilaDe(cut, "Empresa").QuerySelectorAll("td")[3].TextContent.Should().Be("Pablo Soto", "las demás cuentas se resuelven igual");
    }

    [Fact]
    public void Un_Usuario_simulado_cuyo_nombre_no_se_sirve_tampoco_sale_como_guion_ni_como_eliminado()
    {
        var simulado = Guid.NewGuid();
        var actorReal = Guid.NewGuid();
        _usuarios[actorReal.ToString()] = new ApplicationUser { Id = actorReal, NombreCompleto = "Pablo Soto" };
        _mediador.SinLecturaRegistrada.Add(simulado);
        _mediador.Filas.Add(Fila("CredencialAcceso", "CredencialRevocada", usuarioId: simulado, actorRealId: actorReal));
        var cut = Renderizar();

        var celda = FilasDeLaTabla(cut).Single().QuerySelectorAll("td")[3];
        celda.TextContent.Should().Contain("Nombre no disponible").And.Contain("Pablo Soto");
        celda.TextContent.Should().NotContain("(usuario eliminado)").And.NotContain("—");
    }

    [Fact]
    public async Task Un_nombre_no_servido_no_se_queda_en_la_cache_y_la_carga_siguiente_lo_vuelve_a_pedir()
    {
        var cuenta = Guid.NewGuid();
        _usuarios[cuenta.ToString()] = new ApplicationUser { Id = cuenta, NombreCompleto = "Pablo Soto" };
        _mediador.SinLecturaRegistrada.Add(cuenta);
        _mediador.Filas.AddRange([Fila("Trabajador", "Creado", usuarioId: cuenta), Fila("Documento", "Creado")]);
        var cut = Renderizar();
        FilaDe(cut, "Trabajador").QuerySelectorAll("td")[3].TextContent.Should().Be("Nombre no disponible");

        // La lectura privilegiada ya queda registrada: la carga siguiente (otro filtro) debe volver a pedir el nombre.
        _mediador.SinLecturaRegistrada.Remove(cuenta);
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "Trabajador" });

        FilasDeLaTabla(cut).Should().ContainSingle()
            .Which.QuerySelectorAll("td")[3].TextContent.Should().Be("Pablo Soto",
                "«Nombre no disponible» no es el nombre de la cuenta y no puede quedarse en la caché de nombres");
    }

    [Fact]
    public void La_pantalla_sigue_reservada_al_rol_de_Administrador_tambien_para_las_filas_nuevas()
    {
        // Solo fija el atributo de la página: que la consulta no cruce organizaciones es de RLS y de la integración en CI.
        var atributo = typeof(Features.Auditoria.Pages.Auditoria)
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), inherit: false)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Should().ContainSingle().Which;

        atributo.Roles.Should().Be(Roles.Administrador);
    }
}
