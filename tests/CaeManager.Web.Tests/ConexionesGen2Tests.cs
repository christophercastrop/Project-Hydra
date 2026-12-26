using CaeManager.Domain.Integraciones;
using CaeManager.Application.Common;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Integraciones.Commands.ActualizarLineaWhatsApp;
using CaeManager.Application.Integraciones.Commands.CrearLineaWhatsApp;
using CaeManager.Application.Integraciones.Commands.DesconectarBuzon;
using CaeManager.Application.Integraciones.Commands.ReconocerAvisoHueco;
using CaeManager.Application.Integraciones.Commands.RepararMarcaHueco;
using CaeManager.Application.Integraciones.Queries.ObtenerConexionesIntegracion;
using CaeManager.Application.Integraciones.Queries.ObtenerLineasWhatsApp;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Integraciones.Pages;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Reflection;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

public class ConexionesGen2Tests : BunitContext
{
    private static readonly Guid TenantDePrueba = Guid.NewGuid();

    public ConexionesGen2Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization(); // el modal de línea es ModalFormulario, que localiza sus textos comunes
        Services.AddSingleton<IOptions<Microsoft365GraphOptions>>(Options.Create(Opciones));
        Services.AddSingleton<ITenantActual>(new TenantActualFalso { TenantId = TenantDePrueba });
    }

    /// <summary>La configuración de Microsoft 365 de la página: con URL pública (se puede conectar) salvo que el test la vacíe.</summary>
    private Microsoft365GraphOptions Opciones { get; } = new()
    {
        ClientId = "cliente-secreto-de-prueba",
        ClientSecret = "valor-secreto-de-prueba",
        UrlPublicaBase = "https://app.talveg.test",
    };

    private sealed class MediadorFalso : IMediator
    {
        public IReadOnlyList<ConexionIntegracionListaDto> Conexiones { get; set; } = [];
        public IReadOnlyList<LineaWhatsAppListaDto> Lineas { get; set; } = [];
        public TaskCompletionSource<Result<Guid>>? CrearLineaPendiente { get; set; }
        public TaskCompletionSource<Result>? DesconexionPendiente { get; set; }
        public TaskCompletionSource<bool> CrearLineaIniciada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> DesconexionIniciada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ComandosCrearLinea { get; private set; }
        public int ComandosDesconexion { get; private set; }

        /// <summary>Si se pone, la consulta del listado de conexiones lanza esta excepción.</summary>
        public Exception? FalloConsultaConexiones { get; set; }

        /// <summary>Si se pone, la consulta de las Empresas entre las que se elige lanza esta excepción.</summary>
        public Exception? FalloConsultaEmpresas { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerConexionesIntegracionQuery && FalloConsultaConexiones is { } fallo)
                throw fallo;
            if (request is ObtenerClientesParaSelectorQuery && FalloConsultaEmpresas is { } falloEmpresas)
                throw falloEmpresas;

            object respuesta = request switch
            {
                ObtenerClientesParaSelectorQuery => new[] { new ClienteSelectorDto(Guid.NewGuid(), "Empresa sin rol CAE") },
                ObtenerConexionesIntegracionQuery => Conexiones,
                ObtenerLineasWhatsAppQuery => Lineas,
                CrearLineaWhatsAppCommand => await CrearLineaAsync(),
                ActualizarLineaWhatsAppCommand edicion => await EditarLineaAsync(edicion, cancellationToken),
                DesconectarBuzonCommand => await DesconectarAsync(),
                RepararMarcaHuecoCommand => Reparar(),
                ReconocerAvisoHuecoCommand reconocer => Reconocer(reconocer),
                _ => throw new NotSupportedException(request.GetType().Name)
            };
            return (TResponse)respuesta;
        }

        public List<ActualizarLineaWhatsAppCommand> EdicionesDeLinea { get; } = [];

        private Func<ActualizarLineaWhatsAppCommand, CancellationToken, Task<Result>> EditarLineaAsync { get; set; }
            = (_, _) => throw new InvalidOperationException("Falta preparar la línea de WhatsApp.");

        public void PrepararEdicionDeLinea()
        {
            var datos = LineaDeReparto("reparto");
            var conexion = new ConexionIntegracion(datos.NumeroTelefono, datos.Nombre, proveedor: ProveedorIntegracion.WhatsApp);
            var linea = new LineaWhatsApp(conexion.Id, datos.PhoneNumberId, datos.WabaId, datos.NumeroTelefono,
                "token", datos.Modo, mensajeAutoTriage: datos.MensajeAutoTriage);
            linea.ReemplazarMiembrosPool(datos.MiembrosPool);
            var handler = new ActualizarLineaWhatsAppCommandHandler(
                Doble.De<ILineaWhatsAppRepository>(linea), Doble.De<IConexionIntegracionRepository>(conexion),
                Doble.De<IDirectorioUsuariosService>(), Doble.De<ICurrentUserService>("Administrador"), Doble.De<IUnitOfWork>(1));

            LineaWhatsAppListaDto Leer() => datos with
            {
                LineaId = linea.Id,
                ConexionId = conexion.Id,
                Version = conexion.Version,
                MensajeAutoTriage = linea.MensajeAutoTriage,
                MiembrosPool = linea.MiembrosPool.Select(m => m.UsuarioId).ToList(),
            };

            Lineas = [Leer()];
            EditarLineaAsync = async (edicion, cancellationToken) =>
            {
                EdicionesDeLinea.Add(edicion);
                var resultado = await handler.Handle(edicion, cancellationToken);
                Lineas = [Leer()];
                return resultado;
            };
        }

        public List<ReconocerAvisoHuecoCommand> ComandosReconocimiento { get; } = [];
        public Result ResultadoReconocimiento { get; set; } = Result.Exito();

        private Result Reconocer(ReconocerAvisoHuecoCommand comando)
        {
            ComandosReconocimiento.Add(comando);
            return ResultadoReconocimiento;
        }

        public int ComandosReparacion { get; private set; }

        /// <summary>Lo que devuelve Reparar; antes de devolverlo aplica <see cref="AlReparar"/> (lo que haya en la base).</summary>
        public Result ResultadoReparacion { get; set; } = Result.Exito();
        public Action? AlReparar { get; set; }

        private Result Reparar()
        {
            ComandosReparacion++;
            AlReparar?.Invoke();
            return ResultadoReparacion;
        }

        private async Task<Result<Guid>> CrearLineaAsync()
        {
            ComandosCrearLinea++;
            CrearLineaIniciada.TrySetResult(true);
            return CrearLineaPendiente is null ? Result.Exito(Guid.NewGuid()) : await CrearLineaPendiente.Task;
        }

        private async Task<Result> DesconectarAsync()
        {
            ComandosDesconexion++;
            DesconexionIniciada.TrySetResult(true);
            return DesconexionPendiente is null ? Result.Exito() : await DesconexionPendiente.Task;
        }
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    internal sealed class TenantActualFalso : ITenantActual { public Guid? TenantId { get; init; } }
    internal sealed class ContextoTenantsFalso : ITenantsQueryContext
    {
        public IQueryable<Tenant> Tenants => throw new NotSupportedException();
        public IQueryable<DelegacionTenant> DelegacionesTenant => throw new NotSupportedException();
        public IQueryable<AsignacionOperadorDelegado> AsignacionesOperadorDelegado => throw new NotSupportedException();
        public IQueryable<RegistroActividadSoporte> RegistrosActividadSoporte => throw new NotSupportedException();
    }
    internal sealed class AlmacenUsuariosFalso : IUserStore<ApplicationUser>
    {
        public void Dispose() { }
        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken token) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken token) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByIdAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByNameAsync(string name, CancellationToken token) => throw new NotSupportedException();
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken token) => throw new NotSupportedException();
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken token) => throw new NotSupportedException();
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken token) => throw new NotSupportedException();
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? name, CancellationToken token) => throw new NotSupportedException();
        public Task SetUserNameAsync(ApplicationUser user, string? name, CancellationToken token) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken token) => throw new NotSupportedException();
    }

    private static DirectorioUsuariosTenant Directorio(IReadOnlyDictionary<Guid, string> nombres)
    {
        var tenant = new TenantActualFalso();
        var identidad = new CaeManagerDbContext(new DbContextOptionsBuilder<CaeManagerDbContext>().Options,
            DataProtectionProvider.Create(nameof(ConexionesGen2Tests)), tenant);
        return new DirectorioConNombres(nombres, new UserManager<ApplicationUser>(new AlmacenUsuariosFalso(), null!, null!, null!, null!, null!, null!, null!, null!),
            tenant, identidad);
    }

    private sealed class DirectorioConNombres(
        IReadOnlyDictionary<Guid, string> nombres, UserManager<ApplicationUser> usuarios, TenantActualFalso tenant, CaeManagerDbContext identidad)
        : DirectorioUsuariosTenant(usuarios, new ContextoTenantsFalso(), tenant, new PuertaAccesoDatos(), identidad, null!)
    {
        public override Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(
            IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(
                nombres.Where(n => usuarioIds.Contains(n.Key)).ToDictionary(n => n.Key, n => n.Value));
    }

    private IRenderedComponent<Conexiones> Renderizar(MediadorFalso? mediador = null, IReadOnlyDictionary<Guid, string>? nombres = null)
    {
        Services.AddScoped<IMediator>(_ => mediador ?? new MediadorFalso());
        Services.AddScoped<ToastService>();
        Services.AddScoped(_ => Directorio(nombres ?? new Dictionary<Guid, string>()));
        return Render<Conexiones>();
    }

    /// <summary>
    /// Cancelar en la pantalla de Microsoft (access_denied → ?error=cancelado) es una
    /// decisión de la persona: aviso informativo, no rojo. Un fallo real del callback
    /// sigue saliendo como error.
    /// </summary>
    [Theory]
    [InlineData("cancelado", TonoToast.Info, "Conexión cancelada.")]
    [InlineData("autenticacion", TonoToast.Error, "No pudimos autenticar con Microsoft")]
    [InlineData("solicitud", TonoToast.Error, "No pudimos completar la conexión.")]
    [InlineData("ya-conectado", TonoToast.Error, "Ese buzón ya está conectado")]
    [InlineData("sin-acceso-compartido", TonoToast.Error, "TALVEG no puede abrir ese buzón compartido.")]
    // Cada fallo del callback tiene su código cerrado y su texto: solo «configuracion» y «url-publica» hablan de configuración.
    [InlineData("configuracion", TonoToast.Error, "La conexión con Microsoft 365 está a medias en este entorno")]
    [InlineData("url-publica", TonoToast.Error, "La conexión con Microsoft 365 no está disponible en este entorno")]
    [InlineData("canje-tokens", TonoToast.Error, "Microsoft no aceptó la autorización para conectar el buzón.")]
    [InlineData("permisos-microsoft", TonoToast.Error, "Microsoft no concedió los permisos necesarios. Vuelve a conectar y acepta los permisos, o pide a tu administrador de Microsoft 365 que los conceda.")]
    [InlineData("sin-buzon-exchange", TonoToast.Error, "Esta cuenta de Microsoft no tiene buzón de Exchange Online (licencia sin correo o cuenta solo de administración). Conecta una cuenta con correo de Outlook.")]
    [InlineData("error-microsoft", TonoToast.Error, "Microsoft canceló la conexión o devolvió un error.")]
    [InlineData("solo-administrador", TonoToast.Error, "Solo el Administrador puede conectar un buzón de Microsoft 365.")]
    public void El_resultado_del_callback_de_Microsoft_sale_con_su_tono(string codigo, TonoToast tono, string texto)
    {
        var aviso = RenderizarConError(codigo);

        aviso.Tono.Should().Be(tono);
        aviso.Mensaje.Should().StartWith(texto);
    }

    private ToastMensaje RenderizarConError(string codigo)
    {
        Services.AddScoped<IMediator>(_ => new MediadorFalso());
        Services.AddScoped<ToastService>();
        Services.AddScoped(_ => Directorio(new Dictionary<Guid, string>()));
        // [SupplyParameterFromQuery]: se llega navegando, igual que desde el callback.
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("integraciones?error=" + Uri.EscapeDataString(codigo));

        Render<Conexiones>();

        return Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Subject;
    }

    /// <summary>
    /// El código de «?error=» es cerrado: uno desconocido, o escrito a mano en la barra de direcciones (un texto del proveedor, un
    /// guion, una URL), cae en el mensaje genérico y no se refleja en ningún sitio.
    /// </summary>
    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("https://sitio-ajeno.example/entra")]
    [InlineData("invalid_scope: AADSTS70011 The provided value for the input parameter 'scope' is not valid")]
    [InlineData("CONFIGURACION")]
    [InlineData("cancelado ")]
    public void Un_codigo_desconocido_cae_en_el_mensaje_generico_sin_reflejar_la_query(string codigo)
    {
        var aviso = RenderizarConError(codigo);

        aviso.Tono.Should().Be(TonoToast.Error);
        aviso.Mensaje.Should().Be("No pudimos completar la conexión.");
        aviso.Mensaje.Should().NotContain("script").And.NotContain("sitio-ajeno").And.NotContain("AADSTS");
    }

    /// <summary>
    /// Cada código que declara <c>ConectarMicrosoft365Endpoints</c> (leído por reflexión, así una constante nueva entra sola) tiene
    /// su texto propio en Conexiones; solo «solicitud» cae a propósito en el genérico (state caducado o de otra cuenta).
    /// </summary>
    [Theory]
    [MemberData(nameof(CodigosDelEndpoint))]
    public void Cada_codigo_que_declara_el_endpoint_tiene_su_texto_en_Conexiones(string codigo)
    {
        var aviso = RenderizarConError(codigo);

        if (codigo == "solicitud")
            aviso.Mensaje.Should().Be("No pudimos completar la conexión.");
        else
            aviso.Mensaje.Should().NotBe("No pudimos completar la conexión.", $"«{codigo}» necesita su propio texto");
    }

    public static TheoryData<string> CodigosDelEndpoint()
    {
        const string raiz = "/integraciones?error=";
        var codigos = typeof(CaeManager.Web.Features.Integraciones.Endpoints.ConectarMicrosoft365Endpoints)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.StartsWith("Redireccion", StringComparison.Ordinal))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Where(r => r.StartsWith(raiz, StringComparison.Ordinal))
            .Select(r => r[raiz.Length..]);
        var datos = new TheoryData<string>();
        foreach (var codigo in codigos) datos.Add(codigo);
        return datos;
    }

    /// <summary>Cada motivo del callback tiene su texto en catalán, distinto del genérico y sin valores de configuración.</summary>
    [Theory]
    [InlineData("autenticacion", "No hem pogut autenticar amb Microsoft.")]
    [InlineData("configuracion", "La connexió amb Microsoft 365 està a mitges en aquest entorn")]
    [InlineData("url-publica", "La connexió amb Microsoft 365 encara no està disponible en aquest entorn.")]
    [InlineData("canje-tokens", "Microsoft no ha acceptat l'autorització per connectar la bústia.")]
    [InlineData("permisos-microsoft", "Microsoft no ha concedit els permisos necessaris.")]
    [InlineData("sin-buzon-exchange", "Aquest compte de Microsoft no té bústia d'Exchange Online")]
    [InlineData("error-microsoft", "Microsoft ha cancel·lat la connexió o ha retornat un error.")]
    [InlineData("solo-administrador", "Només l'Administrador pot connectar una bústia de Microsoft 365.")]
    public void Cada_motivo_del_callback_tiene_su_texto_en_catalan(string codigo, string texto)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("ca-ES");

            var aviso = RenderizarConError(codigo);

            aviso.Mensaje.Should().StartWith(texto);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    /// <summary>
    /// Sin la URL pública de la aplicación el endpoint de conectar no puede arrancar el flujo OAuth: la página no ofrece ni el
    /// enlace ni los campos del propietario y lo explica, sin enseñar valores de configuración.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Sin_URL_publica_no_se_ofrece_conectar_y_el_aviso_no_enseña_la_configuracion(string? urlPublica)
    {
        Opciones.UrlPublicaBase = urlPublica;

        var cut = Renderizar();

        cut.FindAll("a.enlace-conectar-microsoft").Should().BeEmpty();
        cut.FindAll(".acciones-conexion-buzon").Should().BeEmpty();
        var aviso = cut.Find("[data-testid=aviso-conexion-no-disponible]");
        aviso.GetAttribute("role").Should().Be("status");
        aviso.TextContent.Should().Contain("Soporte TALVEG");
        cut.Markup.Should().NotContain("cliente-secreto-de-prueba").And.NotContain("valor-secreto-de-prueba")
            .And.NotContain("Integraciones:Microsoft365").And.NotContain("UrlPublicaBase");
    }

    [Fact]
    public void Con_URL_publica_se_ofrece_conectar_y_no_hay_aviso()
    {
        var cut = Renderizar();

        var enlace = cut.Find("a.enlace-conectar-microsoft");
        enlace.GetAttribute("href").Should().StartWith("/integraciones/conectar-microsoft365");
        enlace.GetAttribute("data-enhance-nav").Should().Be("false",
            "página completa: la navegación mejorada seguiría el 302 a Microsoft con un fetch que la CSP bloquea");
        cut.FindAll("[data-testid=aviso-conexion-no-disponible]").Should().BeEmpty();
    }

    private static Task InvocarAsync(Conexiones instancia, string nombre, params object?[] argumentos) =>
        (Task)instancia.GetType().GetMethod(nombre, BindingFlags.Instance | BindingFlags.NonPublic, null,
            argumentos.Select(a => a?.GetType() ?? typeof(object)).ToArray(), null)!
            .Invoke(instancia, argumentos)!;

    private static void Invocar(Conexiones instancia, string nombre, params object?[] argumentos) =>
        instancia.GetType().GetMethod(nombre, BindingFlags.Instance | BindingFlags.NonPublic, null,
            argumentos.Select(a => a?.GetType() ?? typeof(object)).ToArray(), null)!
            .Invoke(instancia, argumentos);

    private static void FijarCampo(Conexiones instancia, string nombre, object valor) =>
        instancia.GetType().GetField(nombre, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(instancia, valor);

    [Fact]
    public void Dibuja_los_dos_bloques_y_el_selector_no_puede_pasarse_por_vacio()
    {
        var cut = Renderizar();

        var titulos = cut.FindAll("h2").Select(x => x.TextContent.Trim());
        titulos.Should().NotBeEmpty("el control positivo prueba que hay títulos de bloque observables");
        titulos.Should().Contain(["Buzones de Microsoft 365", "Líneas de WhatsApp"]);
        var opciones = cut.FindAll("select option");
        opciones.Should().NotBeEmpty("el control positivo prueba que el selector se renderizó");
        opciones.Select(x => x.TextContent.Trim()).Should().Contain("Empresa sin rol CAE");
    }

    [Fact]
    public void El_enlace_de_Microsoft_y_las_acciones_tienen_estilo_local()
    {
        var cut = Renderizar();

        cut.Find("a.enlace-conectar-microsoft").GetAttribute("href").Should().Be("/integraciones/conectar-microsoft365");
        var accionesBuzon = cut.FindAll(".acciones-conexion-buzon");
        accionesBuzon.Should().NotBeEmpty("el control positivo prueba que el bloque de acciones es observable");
        accionesBuzon.Should().ContainSingle();
        var accionesWhatsapp = cut.FindAll(".acciones-lineas-whatsapp");
        accionesWhatsapp.Should().NotBeEmpty("el control positivo prueba que el bloque de acciones es observable");
        accionesWhatsapp.Should().ContainSingle();
    }

    [Fact]
    public void El_enlace_de_Microsoft_sale_por_navegacion_completa_porque_redirige_fuera_del_sitio()
    {
        // La navegación mejorada de Blazor haría fetch al endpoint, que responde 302 a login.microsoftonline.com,
        // y la CSP (connect-src 'self') bloquearía el seguimiento: la barra cambiaría y la página no.
        Renderizar().Find("a.enlace-conectar-microsoft").GetAttribute("data-enhance-nav").Should().Be("false");
    }

    [Fact]
    public void La_cabecera_tiene_subtitulo_corto_pie_y_conserva_el_explorador_tecnico_y_el_enlace_de_conexion()
    {
        var cut = Renderizar();

        // «Añadir buzón» (E31) vive en Buzones, con su cajón de propietario; en Conexiones el enlace sigue junto a los selectores.
        var conectar = cut.Find("a.enlace-conectar-microsoft");
        conectar.TextContent.Trim().Should().Contain("Conectar buzón de Microsoft 365");
        conectar.Closest(".acciones-conexion-buzon").Should().NotBeNull("el enlace sigue junto a los selectores de propietario");

        cut.Markup.Should().NotContain("solo lee", "TALVEG también envía con estas conexiones: el subtítulo no afirma un permiso que no es");
        cut.Markup.Should().Contain("Buzones de Microsoft 365 conectados a Comunicaciones.");
        cut.Find("a[href='/comunicaciones/buzon']").TextContent.Should().Contain("explorador técnico del buzón");
        cut.Find("p.pie-buzones").TextContent.Should().Contain("solo lo ve su propietario");
    }
    [Fact]
    public async Task Los_selectores_de_propietario_son_excluyentes_y_conservan_la_url_correcta()
    {
        var cut = Renderizar();
        var selectores = cut.FindAll("select");
        selectores.Count.Should().BeGreaterThanOrEqualTo(2, "el control positivo prueba que los dos selectores están en el DOM");

        selectores[0].Change(selectores[0].QuerySelectorAll("option")[1].GetAttribute("value"));

        cut.FindAll("select")[1].HasAttribute("disabled").Should().BeTrue();
        cut.Find("a.enlace-conectar-microsoft").GetAttribute("href").Should().Contain("clienteId=");

        selectores[0].Change(string.Empty);
        await cut.InvokeAsync(() => Invocar(cut.Instance, "SeleccionarGestorPropietario", Guid.NewGuid().ToString()));
        // La invocacion por reflexion no es un evento de la interfaz: sin repintar, el marcado sigue siendo el anterior.
        cut.Render();

        cut.FindAll("select")[0].HasAttribute("disabled").Should().BeTrue();
        cut.Find("a.enlace-conectar-microsoft").GetAttribute("href").Should().Contain("gestorPropietarioId=");
    }

    [Fact]
    public async Task Guardar_linea_no_envia_un_segundo_comando_mientras_el_primero_sigue_pendiente()
    {
        var mediador = new MediadorFalso { CrearLineaPendiente = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var cut = Renderizar(mediador);
        var instancia = cut.Instance;

        await cut.InvokeAsync(() => Invocar(instancia, "AbrirAltaLinea"));
        var primerGuardado = cut.InvokeAsync(() => InvocarAsync(instancia, "GuardarLineaAsync"));
        await mediador.CrearLineaIniciada.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Con la guarda rota, el segundo guardado espera al comando pendiente: el limite hace que falle en vez de colgarse.
        await cut.InvokeAsync(() => InvocarAsync(instancia, "GuardarLineaAsync")).WaitAsync(TimeSpan.FromSeconds(10));
        mediador.ComandosCrearLinea.Should().Be(1);

        await cut.InvokeAsync(() => mediador.CrearLineaPendiente.TrySetResult(Result.Exito(Guid.NewGuid())));
        await primerGuardado.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Desconexion_pendiente_no_permite_cerrar_ni_cambiar_la_conexion_vigente()
    {
        var primera = new ConexionIntegracionListaDto(Guid.NewGuid(), "primera@ejemplo.test", "Primera", null, null,
            EstadoConexionIntegracion.Habilitada, DateTime.UtcNow, null, null);
        var segunda = primera with { Id = Guid.NewGuid(), BuzonEmail = "segunda@ejemplo.test" };
        var mediador = new MediadorFalso
        {
            Conexiones = [primera, segunda],
            DesconexionPendiente = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var cut = Renderizar(mediador);
        var instancia = cut.Instance;

        await cut.InvokeAsync(() => Invocar(instancia, "AbrirDesconexion", primera));
        var desconexion = cut.InvokeAsync(() => InvocarAsync(instancia, "DesconectarAsync"));
        await mediador.DesconexionIniciada.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await cut.InvokeAsync(async () =>
        {
            await InvocarAsync(instancia, "CerrarModalDesconexion", false);
            Invocar(instancia, "AbrirDesconexion", segunda);
        });
        // Cerrar y abrir se invocan por reflexion: no repintan. Sin Render, el dialogo leido es el anterior
        // y el test pasa con la guarda de AbrirDesconexion quitada (mutacion X3).
        cut.Render();
        var dialogo = cut.Find(".modal-contenido").TextContent;
        dialogo.Should().Contain("primera@ejemplo.test");
        dialogo.Should().NotContain("segunda@ejemplo.test");
        mediador.ComandosDesconexion.Should().Be(1);

        await cut.InvokeAsync(() => mediador.DesconexionPendiente.TrySetResult(Result.Exito()));
        await desconexion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// Codex, ronda 17, hallazgo medio: con ConexionIntegracion.MarcaHuecoNoGuardada la conexión ya quedó Deshabilitada,
    /// pero la pantalla seguía mostrándola Habilitada. Ante cualquier fallo se recarga el listado, el aviso de error se
    /// conserva y el modal sigue abierto para volver a intentarlo.
    /// </summary>
    [Fact]
    public async Task Un_fallo_al_desconectar_recarga_el_listado_y_conserva_el_error()
    {
        var buzon = Buzon("cae");
        var mediador = new MediadorFalso
        {
            Conexiones = [buzon],
            DesconexionPendiente = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var cut = Renderizar(mediador);
        var instancia = cut.Instance;
        cut.FindAll("td.acciones-conexion button").Should().ContainSingle("control: antes del fallo se puede desconectar");

        await cut.InvokeAsync(() => Invocar(instancia, "AbrirDesconexion", buzon));
        var desconexion = cut.InvokeAsync(() => InvocarAsync(instancia, "DesconectarAsync"));
        await mediador.DesconexionIniciada.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Lo que hay en la base cuando vuelve el fallo: la desconexión sí se guardó.
        mediador.Conexiones = [buzon with { Estado = EstadoConexionIntegracion.Deshabilitada }];
        await cut.InvokeAsync(() => mediador.DesconexionPendiente.TrySetResult(Result.Fallo(Error.Crear(
            "ConexionIntegracion.MarcaHuecoNoGuardada",
            "Hemos desconectado el buzón, pero no hemos podido registrar desde cuándo dejó de recibirse su correo."))));
        await desconexion.WaitAsync(TimeSpan.FromSeconds(10));

        // El desenlace llega por reflexión y no repinta: sin Render se leería la tabla anterior.
        cut.Render();
        cut.FindAll("tr").Single(fila => fila.TextContent.Contains(buzon.BuzonEmail)).TextContent.Should().Contain("Deshabilitada");
        cut.FindAll("td.acciones-conexion button").Should().BeEmpty("una Deshabilitada no ofrece Desconectar en la fila");
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Tono.Should().Be(TonoToast.Error);
        cut.Find(".modal-contenido").TextContent.Should().Contain(buzon.BuzonEmail, "el modal sigue abierto para reintentar");
    }

    /// <summary>
    /// Codex, ronda 18, hallazgo medio (Conexiones.razor.cs:332): la recarga tras el fallo solo capturaba la cancelación;
    /// si la consulta fallaba, la excepción salía del manejador. Ahora el error del comando sigue visible, un aviso aparte
    /// dice que el listado no se actualizó y el modal sigue abierto.
    /// </summary>
    [Fact]
    public async Task Si_la_recarga_tras_un_fallo_al_desconectar_falla_conserva_el_error_y_avisa_de_la_recarga()
    {
        var buzon = Buzon("cae");
        var mediador = new MediadorFalso
        {
            Conexiones = [buzon],
            DesconexionPendiente = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var cut = Renderizar(mediador);
        var instancia = cut.Instance;

        await cut.InvokeAsync(() => Invocar(instancia, "AbrirDesconexion", buzon));
        var desconexion = cut.InvokeAsync(() => InvocarAsync(instancia, "DesconectarAsync"));
        await mediador.DesconexionIniciada.Task.WaitAsync(TimeSpan.FromSeconds(10));

        mediador.FalloConsultaConexiones = new InvalidOperationException("base caída");
        await cut.InvokeAsync(() => mediador.DesconexionPendiente.TrySetResult(Result.Fallo(Error.Crear(
            "ConexionIntegracion.MarcaHuecoNoGuardada",
            "Hemos desconectado el buzón, pero no hemos podido registrar desde cuándo dejó de recibirse su correo."))));
        var completar = () => desconexion.WaitAsync(TimeSpan.FromSeconds(10));
        await completar.Should().NotThrowAsync("la excepción de la consulta no sale del manejador");

        cut.Render();
        var mensajes = Services.GetRequiredService<ToastService>().Mensajes;
        mensajes.Should().HaveCount(2);
        mensajes.Should().OnlyContain(m => m.Tono == TonoToast.Error);
        mensajes.Select(m => m.Mensaje).Should().Contain(t => t.Contains("no hemos podido registrar"), "el error del comando sigue visible");
        mensajes.Select(m => m.Mensaje).Should().Contain(t => t.Contains("No pudimos actualizar el listado"));
        cut.Find(".modal-contenido").TextContent.Should().Contain(buzon.BuzonEmail, "el modal sigue abierto para reintentar");

        // Codex, ronda 19, hallazgo medio (Conexiones.razor.cs:168-172): el listado anterior, con la conexión aún
        // Habilitada y su acción Desconectar, seguía a la vista. Ahora se vacía y queda solo el aviso, sin acciones.
        await cut.InvokeAsync(() => InvocarAsync(instancia, "CerrarModalDesconexion", false));
        cut.Render();
        cut.FindAll("tr").Where(f => f.TextContent.Contains(buzon.BuzonEmail)).Should().BeEmpty("el listado anterior no queda a la vista");
        cut.FindAll("td.acciones-conexion button").Should().BeEmpty("ninguna acción sobre datos viejos");
        cut.Find("[data-testid='aviso-listado-no-actualizado']").TextContent.Should().Contain("No pudimos actualizar el listado");
        cut.FindAll("[data-testid='aviso-lineas-no-actualizadas']").Should().ContainSingle("tampoco las líneas de WhatsApp");
    }

    /// <summary>
    /// La siguiente carga que sí termina vuelve a mostrar el listado: el aviso no se queda pegado (control del anterior).
    /// </summary>
    [Fact]
    public async Task Tras_una_carga_fallida_la_siguiente_que_termina_vuelve_a_mostrar_el_listado()
    {
        var buzon = Buzon("cae") with { Estado = EstadoConexionIntegracion.Deshabilitada, HuecoSinRegistrar = true };
        var mediador = new MediadorFalso
        {
            Conexiones = [buzon],
            FalloConsultaConexiones = new InvalidOperationException("base caída"),
        };
        var cut = Renderizar(mediador);
        cut.FindAll("[data-testid='aviso-listado-no-actualizado']").Should().ContainSingle("la carga inicial falló");
        cut.FindAll("[data-testid='accion-reparar-hueco']").Should().BeEmpty();

        mediador.FalloConsultaConexiones = null;
        await cut.InvokeAsync(() => InvocarAsync(cut.Instance, "RecargarSinPropagarAsync"));
        cut.Render();

        cut.FindAll("[data-testid='aviso-listado-no-actualizado']").Should().BeEmpty();
        cut.FindAll("[data-testid='accion-reparar-hueco']").Should().ContainSingle();
    }

    /// <summary>
    /// Codex, ronda 19, hallazgo medio: tras Reparar, una recarga que falla tampoco deja la fila anterior con su acción.
    /// </summary>
    [Fact]
    public async Task Si_la_recarga_tras_Reparar_falla_no_quedan_la_fila_ni_su_accion()
    {
        var registro = new RegistroQueCapturaTodo<Conexiones>();
        Services.AddSingleton<ILogger<Conexiones>>(registro);
        var buzon = Buzon("cae") with { Estado = EstadoConexionIntegracion.Deshabilitada, HuecoSinRegistrar = true };
        var mediador = new MediadorFalso { Conexiones = [buzon] };
        mediador.AlReparar = () => mediador.FalloConsultaConexiones = new InvalidOperationException("Fallo de lectura de persona@ejemplo.test.");
        var cut = Renderizar(mediador);

        await cut.InvokeAsync(() => cut.Find("[data-testid='accion-reparar-hueco']").Click());
        cut.Render();

        mediador.ComandosReparacion.Should().Be(1, "control: se reparó");
        cut.FindAll("[data-testid='accion-reparar-hueco']").Should().BeEmpty();
        cut.FindAll("tr").Where(f => f.TextContent.Contains(buzon.BuzonEmail)).Should().BeEmpty();
        cut.FindAll("[data-testid='aviso-listado-no-actualizado']").Should().ContainSingle();
        registro.DebeEstarLimpioDeDatosPersonales("persona@ejemplo.test");
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain("Error al recargar las conexiones tras un fallo.")
            .And.Contain($"TenantId={TenantDePrueba}")
            .And.Contain("Diagnostico=InvalidOperationException");
    }

    [Fact]
    public async Task Si_reparar_el_hueco_lanza_se_registra_la_conexion_sin_datos_personales()
    {
        var registro = new RegistroQueCapturaTodo<Conexiones>();
        Services.AddSingleton<ILogger<Conexiones>>(registro);
        var buzon = Buzon("cae") with { Estado = EstadoConexionIntegracion.Deshabilitada, HuecoSinRegistrar = true };
        var mediador = new MediadorFalso
        {
            Conexiones = [buzon],
            AlReparar = () => throw new InvalidOperationException("Falló la reparación para persona@ejemplo.test.")
        };
        var cut = Renderizar(mediador);

        await cut.InvokeAsync(() => cut.Find("[data-testid='accion-reparar-hueco']").Click());

        mediador.ComandosReparacion.Should().Be(1);
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Tono.Should().Be(TonoToast.Error);
        registro.DebeEstarLimpioDeDatosPersonales("persona@ejemplo.test");
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain($"Error al reparar la marca del hueco de la conexión {buzon.Id}.")
            .And.Contain($"ConexionId={buzon.Id}")
            .And.Contain("Diagnostico=InvalidOperationException");
    }

    /// <summary>
    /// Codex, ronda 18, hallazgo medio (Conexiones.razor.cs:325): una Deshabilitada no ofrece Desconectar en la fila, así
    /// que cerrar el modal dejaba sin forma de reparar. Con la marca del hueco por registrar guardada en la conexión, la
    /// fila avisa «Hueco sin registrar» y ofrece Reparar. Codex, ronda 19, hallazgo alto: Reparar enviaba Desconectar, que
    /// desconecta si otra sesión reactivó la conexión; ahora envía su propio comando y nunca Desconectar.
    /// </summary>
    [Fact]
    public async Task Una_deshabilitada_con_el_hueco_sin_registrar_avisa_y_Reparar_envia_la_reparacion()
    {
        var conHueco = Buzon("cae") with { Estado = EstadoConexionIntegracion.Deshabilitada, HuecoSinRegistrar = true };
        var sinHueco = Buzon("otro") with { Estado = EstadoConexionIntegracion.Deshabilitada };
        var mediador = new MediadorFalso { Conexiones = [conHueco, sinHueco] };
        var cut = Renderizar(mediador);

        var filaConHueco = cut.FindAll("tr").Single(f => f.TextContent.Contains(conHueco.BuzonEmail));
        filaConHueco.QuerySelector("[data-testid='aviso-hueco-sin-registrar']")!.TextContent.Should().StartWith("Hueco sin registrar");
        cut.FindAll("tr").Single(f => f.TextContent.Contains(sinHueco.BuzonEmail))
            .QuerySelectorAll("td.acciones-conexion button").Should().BeEmpty("sin nada que reparar, ninguna acción");

        await cut.InvokeAsync(() => cut.Find("[data-testid='accion-reparar-hueco']").Click());

        mediador.ComandosReparacion.Should().Be(1);
        mediador.ComandosDesconexion.Should().Be(0, "Reparar nunca envía Desconectar");
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Tono.Should().Be(TonoToast.Exito);
    }

    /// <summary>
    /// Otra sesión reactivó la conexión después de cargar la fila: Reparar devuelve que ya no está Deshabilitada, la
    /// pantalla avisa del error y recarga el estado real (Habilitada), sin la acción Reparar.
    /// </summary>
    [Fact]
    public async Task Si_la_conexion_ya_no_esta_Deshabilitada_Reparar_avisa_y_muestra_su_estado_real()
    {
        var buzon = Buzon("cae") with { Estado = EstadoConexionIntegracion.Deshabilitada, HuecoSinRegistrar = true };
        var mediador = new MediadorFalso
        {
            Conexiones = [buzon],
            ResultadoReparacion = Result.Fallo(Error.Crear(RepararMarcaHuecoCommandHandler.CodigoNoDeshabilitada, "Este buzón ya no está desconectado.")),
        };
        mediador.AlReparar = () => mediador.Conexiones = [buzon with { Estado = EstadoConexionIntegracion.Habilitada, HuecoSinRegistrar = false }];
        var cut = Renderizar(mediador);

        await cut.InvokeAsync(() => cut.Find("[data-testid='accion-reparar-hueco']").Click());
        cut.Render();

        mediador.ComandosDesconexion.Should().Be(0);
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Tono.Should().Be(TonoToast.Error);
        cut.FindAll("tr").Single(f => f.TextContent.Contains(buzon.BuzonEmail)).TextContent.Should().Contain("Habilitada");
        cut.FindAll("[data-testid='accion-reparar-hueco']").Should().BeEmpty();
    }

    [Fact]
    public async Task El_desenlace_de_guardado_obsoleto_no_desbloquea_el_modal_vigente()
    {
        var mediador = new MediadorFalso { CrearLineaPendiente = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var cut = Renderizar(mediador);
        var instancia = cut.Instance;

        await cut.InvokeAsync(() => Invocar(instancia, "AbrirAltaLinea"));
        var guardado = cut.InvokeAsync(() => InvocarAsync(instancia, "GuardarLineaAsync"));
        await mediador.CrearLineaIniciada.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cut.InvokeAsync(() => FijarCampo(instancia, "_generacionOperacionLinea", 2L));

        await cut.InvokeAsync(() => mediador.CrearLineaPendiente.TrySetResult(Result.Exito(Guid.NewGuid())));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        // El desenlace llega por reflexion y no repinta: sin Render se lee el modal anterior y el test pasa
        // aunque el desenlace obsoleto cierre el modal (mutacion X2).
        cut.Render();
        var guardar = cut.FindAll("button").Where(x => x.ClassList.Contains("boton-espera-boton")).ToList();
        guardar.Should().NotBeEmpty("el control positivo prueba que el modal vigente sigue renderizado");
        guardar.Should().ContainSingle().Which.HasAttribute("disabled").Should().BeTrue();
    }

    // ---------------------------------------------------------------- atajos de lista (I-13 c)
    // Decisión del propietario (opción C, 2026-09-17): j/k recorren la tabla con foco (Buzones de
    // Microsoft 365 o Líneas de WhatsApp); se cambia de tabla con Tab o con un clic en la otra
    // tabla; sin foco previo, la tabla activa es Buzones de Microsoft 365; x y Enter sobre una fila
    // no hacen nada. Una sola instancia de AtajosListaTeclado para toda la página — Codex midió que
    // dos no conviven (AtajosListaTeclado.razor:17-23, atajos-lista.js:60-88); FindComponent (en
    // singular) en vez de FindComponents ya falla si hubiera una segunda instancia.
    //
    // El guarda "con un <input> enfocado, j no hace nada" vive entero en atajos-lista.js (frozen,
    // fuera de alcance de este incremento) y no pasa por RecibirAtajo: ningún otro Gen2Tests de la
    // suite lo cubre en bUnit por el mismo motivo — no hay JS real corriendo bajo JSInterop.Loose.

    private static Task Atajo(IRenderedComponent<Conexiones> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo(tecla));

    private static IElement? FilaEnfocada(IRenderedComponent<Conexiones> cut) =>
        cut.FindAll("tr.fila-enfocada").SingleOrDefault();

    private static ConexionIntegracionListaDto Buzon(string nombre) =>
        new(Guid.NewGuid(), $"{nombre}@ejemplo.test", nombre, null, null, EstadoConexionIntegracion.Habilitada, DateTime.UtcNow, null, null);

    private static LineaWhatsAppListaDto Linea(string nombre) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), nombre, "+34600000000", $"pnid-{nombre}", $"waba-{nombre}",
            ModoAsignacionLinea.GestorFijo, null, [], null, null, null, EstadoConexionIntegracion.Habilitada, null);

    /// <summary>
    /// Habilitada pero sin identidad verificada en la ventana: la ingesta deja el correo en espera y no se envía nada
    /// desde el buzón. Sin este aviso nadie lo vería, porque el estado sigue siendo Habilitada.
    /// </summary>
    [Fact]
    public void Un_buzon_sin_identidad_verificada_muestra_el_aviso_y_uno_verificado_no()
    {
        var sinVerificar = Buzon("sinverificar") with { IdentidadSinVerificar = true };
        var cut = Renderizar(new MediadorFalso { Conexiones = [sinVerificar, Buzon("verificado")] });

        var avisos = cut.FindAll("[data-testid=aviso-identidad-sin-verificar]");
        avisos.Should().ContainSingle();
        avisos[0].TextContent.Should().Contain("en espera");
        avisos[0].Closest("tr")!.TextContent.Should().Contain("sinverificar@ejemplo.test");
    }

    /// <summary>
    /// Avisos de correo que no se ve en Bandeja: retenido, descartado tras sus intentos y no recuperado tras una caída.
    /// Cada uno sale solo en su fila, y una conexión sin ellos no muestra ninguno.
    /// </summary>
    [Fact]
    public void Los_avisos_de_correo_retenido_descartado_y_no_recuperado_salen_en_su_fila()
    {
        var retenido = Buzon("retenido") with { CorreoRetenido = true };
        var descartado = Buzon("descartado") with { CorreoDescartado = true };
        var noRecuperado = Buzon("norecuperado") with { CorreoNoRecuperadoDesdeUtc = new DateTime(2026, 11, 2, 9, 30, 0, DateTimeKind.Utc) };
        var cut = Renderizar(new MediadorFalso { Conexiones = [retenido, descartado, noRecuperado, Buzon("sano")] });

        var avisoRetenido = cut.FindAll("[data-testid=aviso-correo-retenido]").Should().ContainSingle().Subject;
        avisoRetenido.Closest("tr")!.TextContent.Should().Contain("retenido@ejemplo.test");
        var avisoDescartado = cut.FindAll("[data-testid=aviso-correo-descartado]").Should().ContainSingle().Subject;
        avisoDescartado.Closest("tr")!.TextContent.Should().Contain("descartado@ejemplo.test");
        var avisoNoRecuperado = cut.FindAll("[data-testid=aviso-correo-no-recuperado]").Should().ContainSingle().Subject;
        avisoNoRecuperado.Closest("tr")!.TextContent.Should().Contain("norecuperado@ejemplo.test");
        avisoNoRecuperado.TextContent.Should().Contain("02/11/2026 10:30", "la fecha se muestra en hora peninsular");
        avisoNoRecuperado.TextContent.Should().Contain("desaparece cuando se ha recuperado todo", "la recuperación del hueco lo limpia");
        avisoRetenido.TextContent.Should().Contain("Se ingerirá en cuanto se compruebe")
            .And.Contain("puedes pulsar Reactivar")
            .And.Contain("contacta con el soporte de TALVEG")
            .And.NotContain("vuelve a conectar", "otra conexión no libera el correo retenido de esta");
        cut.FindAll("[data-testid=aviso-recuperacion-detenida]").Should().BeEmpty("ninguna recuperación está detenida");
    }

    /// <summary>
    /// Issue #2124, acción Confirmar: solo en la fila con el aviso «posible correo no recuperado» y en el estado en que el
    /// servidor lo acepta (Habilitada y sin hueco por registrar). Las demás acciones de la fila no cambian.
    /// </summary>
    [Fact]
    public void Confirmar_solo_aparece_con_el_aviso_en_una_conexion_Habilitada_sin_hueco_por_registrar()
    {
        var marca = new DateTime(2026, 11, 2, 9, 30, 0, DateTimeKind.Utc);
        var confirmable = Buzon("confirmable") with { CorreoNoRecuperadoDesdeUtc = marca };
        var deshabilitada = Buzon("deshabilitada") with { CorreoNoRecuperadoDesdeUtc = marca, Estado = EstadoConexionIntegracion.Deshabilitada };
        var conError = Buzon("conerror") with { CorreoNoRecuperadoDesdeUtc = marca, Estado = EstadoConexionIntegracion.ConError };
        var porRegistrar = Buzon("porregistrar") with { CorreoNoRecuperadoDesdeUtc = marca, HuecoSinRegistrar = true };
        // Buzón personal de un Gestor CAE: el handler solo deja verlo a su dueño, así que el Administrador no lo confirma.
        var personal = Buzon("personal") with { CorreoNoRecuperadoDesdeUtc = marca, GestorPropietarioId = Guid.NewGuid() };
        var cut = Renderizar(new MediadorFalso { Conexiones = [confirmable, deshabilitada, conError, porRegistrar, personal, Buzon("sano")] });

        var accion = cut.FindAll("[data-testid='accion-confirmar-aviso-hueco']").Should().ContainSingle().Subject;
        var fila = accion.Closest("tr")!;
        fila.TextContent.Should().Contain("confirmable@ejemplo.test");
        accion.TextContent.Trim().Should().Be("Confirmar");
        fila.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Equal(["Confirmar", "Desconectar"],
            "las acciones de Administrador de la fila siguen como antes");
        var avisos = cut.FindAll("[data-testid=aviso-correo-no-recuperado]");
        avisos.Should().HaveCount(5, "el aviso se sigue viendo en todas las que lo tienen");
        avisos.Where(a => a.TextContent.Contains("con Confirmar")).Should().ContainSingle(
            "solo la fila que ofrece Confirmar lo menciona").Which.Closest("tr")!.TextContent.Should().Contain("confirmable@ejemplo.test");
    }

    /// <summary>
    /// El diálogo explica qué se reconoce (posible correo no recuperado desde la fecha del aviso) y qué pasa al confirmar (el
    /// aviso desaparece y queda registrado quién lo dio por revisado). Confirmar envía la fecha que se ve, no otra.
    /// </summary>
    [Fact]
    public async Task El_dialogo_explica_que_se_reconoce_y_Confirmar_envia_la_marca_que_se_ve()
    {
        var marca = new DateTime(2026, 11, 2, 9, 30, 0, DateTimeKind.Utc);
        var buzon = Buzon("cae") with { CorreoNoRecuperadoDesdeUtc = marca };
        var mediador = new MediadorFalso { Conexiones = [buzon] };
        var cut = Renderizar(mediador);
        cut.FindAll("[data-testid='modal-confirmar-aviso-hueco']").Should().BeEmpty("control: el diálogo empieza cerrado");

        await cut.InvokeAsync(() => cut.Find("[data-testid='accion-confirmar-aviso-hueco']").Click());

        mediador.ComandosReconocimiento.Should().BeEmpty("la acción de la fila solo abre el diálogo");
        var texto = cut.Find("[data-testid='modal-confirmar-aviso-hueco']").TextContent;
        texto.Should().Contain("cae@ejemplo.test").And.Contain("no recuperado desde el 02/11/2026 10:30");
        texto.Should().Contain("el aviso desaparece").And.Contain("queda registrado quién lo dio por revisado");

        await cut.InvokeAsync(() => cut.Find("[data-testid='confirmar-aviso-hueco']").Click());

        mediador.ComandosReconocimiento.Should().ContainSingle().Which.Should().Be(new ReconocerAvisoHuecoCommand(buzon.Id, marca));
        cut.FindAll("[data-testid='modal-confirmar-aviso-hueco']").Should().BeEmpty("se cierra al terminar");
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Exito);
    }

    [Fact]
    public async Task Un_rechazo_del_servidor_al_confirmar_se_muestra_y_recarga_el_listado()
    {
        var buzon = Buzon("cae") with { CorreoNoRecuperadoDesdeUtc = new DateTime(2026, 11, 2, 9, 30, 0, DateTimeKind.Utc) };
        var mediador = new MediadorFalso
        {
            Conexiones = [buzon],
            ResultadoReconocimiento = Result.Fallo(Error.Crear(ReconocerAvisoHuecoCommandHandler.CodigoAvisoCambiado, "El aviso de este buzón ha cambiado.")),
        };
        var cut = Renderizar(mediador);
        await cut.InvokeAsync(() => cut.Find("[data-testid='accion-confirmar-aviso-hueco']").Click());
        mediador.Conexiones = [buzon with { CorreoNoRecuperadoDesdeUtc = null }];

        await cut.InvokeAsync(() => cut.Find("[data-testid='confirmar-aviso-hueco']").Click());

        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Error)
            .Which.Mensaje.Should().Contain("ha cambiado");
        cut.FindAll("[data-testid='accion-confirmar-aviso-hueco']").Should().BeEmpty("el listado recargado ya no tiene el aviso");
    }

    /// <summary>
    /// Con permiso: la página solo la abre el rol efectivo Administrador (el del Tenant propietario o el del Operador CAE
    /// externo por Asignación de Operación). Un Gestor CAE no llega a ella, tenga o no cartera; su autoridad sobre la acción
    /// la fija el handler (ReconocerAvisoHuecoCommandHandlerTests).
    /// </summary>
    [Fact]
    public void La_pagina_con_la_accion_Confirmar_es_solo_de_Administrador()
    {
        var autorizacion = typeof(Conexiones).GetCustomAttributes<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Should().ContainSingle().Subject;

        autorizacion.Roles.Should().Be(Roles.Administrador);
    }

    /// <summary>
    /// Issue #2124: una recuperación del hueco detenida en un segundo se avisa en su fila, con el segundo en hora
    /// peninsular y el motivo.
    /// </summary>
    [Fact]
    public void Una_recuperacion_detenida_se_avisa_en_su_fila_con_el_segundo_y_el_motivo()
    {
        var detenida = Buzon("detenida") with
        {
            CorreoNoRecuperadoDesdeUtc = new DateTime(2026, 11, 2, 9, 30, 0, DateTimeKind.Utc),
            RecuperacionDetenidaEnUtc = new DateTime(2026, 11, 2, 9, 45, 17, DateTimeKind.Utc),
        };
        var cut = Renderizar(new MediadorFalso { Conexiones = [detenida, Buzon("sano")] });

        var aviso = cut.FindAll("[data-testid=aviso-recuperacion-detenida]").Should().ContainSingle().Subject;
        aviso.Closest("tr")!.TextContent.Should().Contain("detenida@ejemplo.test");
        aviso.TextContent.Should().Contain("Recuperación detenida en 02/11/2026 10:45:17")
            .And.Contain("demasiados correos en el mismo segundo o página parcial de Graph");
    }

    /// <summary>
    /// Una conexión Deshabilitada no ingiere nada y ninguna acción de la pantalla libera su correo retenido: el aviso no
    /// promete que vaya a entrar ni aconseja Reactivar o volver a conectar, y remite a soporte.
    /// </summary>
    [Fact]
    public void El_aviso_de_correo_retenido_de_una_conexion_desconectada_no_promete_ingesta()
    {
        var desconectada = Buzon("desconectada") with { Estado = EstadoConexionIntegracion.Deshabilitada, CorreoRetenido = true };
        var cut = Renderizar(new MediadorFalso { Conexiones = [desconectada] });

        var aviso = cut.FindAll("[data-testid=aviso-correo-retenido]").Should().ContainSingle().Subject;
        aviso.TextContent.Should().Contain("ya no se ingerirá por sí solo").And.Contain("Contacta con el soporte de TALVEG");
        aviso.TextContent.Should().NotContain("Se ingerirá en cuanto").And.NotContain("Reactivar").And.NotContain("volver a conectar");
    }

    [Fact]
    public void Sin_foco_previo_ninguna_fila_esta_enfocada()
    {
        var cut = Renderizar(new MediadorFalso { Conexiones = [Buzon("primera")], Lineas = [Linea("unica")] });

        FilaEnfocada(cut).Should().BeNull("el control positivo prueba que hay filas para enfocar en las dos tablas y aun así ninguna está marcada");
    }

    [Fact]
    public async Task j_y_k_recorren_los_buzones_de_microsoft365_por_defecto_con_tope_en_ambas_puntas()
    {
        var cut = Renderizar(new MediadorFalso
        {
            Conexiones = [Buzon("primera"), Buzon("segunda")],
            Lineas = [Linea("unica")]
        });

        await Atajo(cut, "j");
        FilaEnfocada(cut)!.QuerySelector("td")!.TextContent.Should().Be("primera@ejemplo.test");

        await Atajo(cut, "j");
        FilaEnfocada(cut)!.QuerySelector("td")!.TextContent.Should().Be("segunda@ejemplo.test");

        await Atajo(cut, "j");
        FilaEnfocada(cut)!.QuerySelector("td")!.TextContent.Should().Be("segunda@ejemplo.test", "la última fila es el tope");

        await Atajo(cut, "k");
        FilaEnfocada(cut)!.QuerySelector("td")!.TextContent.Should().Be("primera@ejemplo.test");

        await Atajo(cut, "k");
        FilaEnfocada(cut)!.QuerySelector("td")!.TextContent.Should().Be("primera@ejemplo.test", "la primera fila es el otro tope");
    }

    [Fact]
    public async Task Solo_hay_una_fila_enfocada_en_toda_la_pagina()
    {
        var cut = Renderizar(new MediadorFalso { Conexiones = [Buzon("primera")], Lineas = [Linea("unica")] });

        await Atajo(cut, "j");

        cut.FindAll("tr.fila-enfocada").Should().ContainSingle(
            "solo puede haber una .fila-enfocada en toda la página (atajos-lista.js enfoca la primera que encuentra con querySelector)");
    }

    /// <summary>Decisión del propietario: se cambia de tabla con un clic en la otra tabla.</summary>
    [Fact]
    public async Task Un_clic_en_lineas_de_whatsapp_activa_esa_tabla_para_j_y_k()
    {
        var cut = Renderizar(new MediadorFalso
        {
            Conexiones = [Buzon("buzon")],
            Lineas = [Linea("primeralinea"), Linea("segundalinea")]
        });

        await cut.Find("section.seccion-lineas-whatsapp").ClickAsync(new MouseEventArgs());
        await Atajo(cut, "j");

        FilaEnfocada(cut)!.QuerySelector("td")!.TextContent.Should().Contain("primeralinea", "el clic activó Líneas de WhatsApp, no Buzones de Microsoft 365");
    }

    /// <summary>Decisión del propietario: se cambia de tabla con Tab — foco real de teclado, no solo clic.</summary>
    [Fact]
    public async Task El_foco_real_de_teclado_en_lineas_de_whatsapp_tambien_activa_esa_tabla()
    {
        var cut = Renderizar(new MediadorFalso
        {
            Conexiones = [Buzon("buzon")],
            Lineas = [Linea("primeralinea")]
        });

        await cut.Find("section.seccion-lineas-whatsapp").TriggerEventAsync("onfocusin", new FocusEventArgs());
        await Atajo(cut, "j");

        FilaEnfocada(cut)!.QuerySelector("td")!.TextContent.Should().Contain("primeralinea");
    }

    /// <summary>Volver a Buzones de Microsoft 365 (clic) tras haber activado Líneas de WhatsApp
    /// devuelve j/k a la primera tabla, aunque la fila que tuviera el foco allí ya no se muestre.</summary>
    [Fact]
    public async Task Volver_a_hacer_clic_en_buzones_devuelve_j_y_k_a_esa_tabla()
    {
        var cut = Renderizar(new MediadorFalso
        {
            Conexiones = [Buzon("elbuzon")],
            Lineas = [Linea("lalinea")]
        });

        await cut.Find("section.seccion-lineas-whatsapp").ClickAsync(new MouseEventArgs());
        await cut.Find("section.seccion-conexiones:not(.seccion-lineas-whatsapp)").ClickAsync(new MouseEventArgs());
        await Atajo(cut, "j");

        FilaEnfocada(cut)!.QuerySelector("td")!.TextContent.Should().Be("elbuzon@ejemplo.test");
    }

    /// <summary>x y Enter sobre una fila no hacen nada: ninguna de las dos tablas tiene selección
    /// múltiple, y Enter solo podría desconectar, reactivar o editar — un atajo de fila no dispara
    /// escrituras (I-13 c).</summary>
    [Theory]
    [InlineData("x")]
    [InlineData("Enter")]
    public async Task Ni_x_ni_Enter_hacen_nada_sobre_una_fila(string tecla)
    {
        var mediador = new MediadorFalso { Conexiones = [Buzon("primera"), Buzon("segunda")] };
        var cut = Renderizar(mediador);
        await Atajo(cut, "j");

        await Atajo(cut, tecla);

        FilaEnfocada(cut)!.QuerySelector("td")!.TextContent.Should().Be("primera@ejemplo.test", "el foco no se mueve");
        cut.FindAll(".modal-contenido").Should().BeEmpty("ninguna de las dos teclas abre ningún diálogo");
        mediador.ComandosDesconexion.Should().Be(0);
    }

    // ------------------------------------------------------------------ S3: ¿Descartar cambios?

    private static bool Preguntando(IRenderedComponent<Conexiones> cut) =>
        cut.FindAll("h2").Any(h => h.TextContent.Trim() == "¿Descartar cambios?");

    private async Task EscribirNombreDeLineaAsync(IRenderedComponent<Conexiones> cut, string nombre)
    {
        var campo = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Nombre");
        await cut.InvokeAsync(() => campo.Instance.ValorChanged.InvokeAsync(nombre));
    }

    /// <summary>
    /// S3: el modal de la línea de WhatsApp es un formulario de diez campos; cerrarlo con la X con algo
    /// escrito pregunta antes de tirarlo, y sin nada escrito cierra directamente.
    /// </summary>
    [Fact]
    public async Task Cerrar_el_modal_de_linea_con_cambios_pregunta_y_sin_cambios_cierra_directamente()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirAltaLinea"));
        cut.Render();

        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-contenido").Should().BeEmpty("sin nada escrito no se pregunta: cierra");

        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirAltaLinea"));
        cut.Render();
        await EscribirNombreDeLineaAsync(cut, "Línea comercial Madrid");
        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());

        Preguntando(cut).Should().BeTrue("con un nombre escrito, la X pregunta");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seguir editando").ClickAsync(new MouseEventArgs());
        Preguntando(cut).Should().BeFalse();
        cut.FindAll(".modal-contenido").Should().ContainSingle("«Seguir editando» deja el formulario abierto");

        await cut.FindAll(".modal-cerrar").Last().ClickAsync(new MouseEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-contenido").Should().BeEmpty("«Descartar cambios» cierra");
    }

    private static LineaWhatsAppListaDto LineaDeReparto(string nombre) =>
        Linea(nombre) with { Modo = ModoAsignacionLinea.PoolInbound, MiembrosPool = [Guid.NewGuid()], MensajeAutoTriage = "¡Hola!" };

    /// <summary>
    /// La instantánea se toma al abrir, en alta y en edición: editar una línea de reparto sin tocar nada
    /// cierra sin preguntar (si la edición heredara la instantánea del alta, preguntaría siempre), y abrir
    /// un alta después de una edición tampoco hereda el estado de la edición.
    /// </summary>
    [Fact]
    public async Task La_instantanea_se_toma_al_abrir_cada_vez_en_edicion_y_en_alta()
    {
        var cut = Renderizar();

        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirEdicionLinea", LineaDeReparto("reparto")));
        cut.Render();
        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-contenido").Should().BeEmpty("editar sin tocar nada cierra sin preguntar");

        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirAltaLinea"));
        cut.Render();
        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-contenido").Should().BeEmpty("un alta recién abierta, tras una edición, parte limpia");
    }

    [Fact]
    public async Task Cambiar_el_token_al_editar_una_linea_hace_que_la_X_pregunte()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirEdicionLinea", LineaDeReparto("reparto")));
        cut.Render();
        var token = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta!.StartsWith("Nuevo token", StringComparison.Ordinal));
        await cut.InvokeAsync(() => token.Instance.ValorChanged.InvokeAsync("EAAB-nuevo"));

        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());

        Preguntando(cut).Should().BeTrue();
    }

    /// <summary>El aviso pide volver a abrirla: al hacerlo tiene que estar lo que guardó la otra persona, con su versión.</summary>
    [Fact]
    public async Task Si_otra_persona_cambio_la_linea_se_avisa_y_al_volver_a_abrirla_se_edita_la_version_vigente()
    {
        var mediador = new MediadorFalso();
        mediador.PrepararEdicionDeLinea();
        var linea = mediador.Lineas.Single();
        var cut = Renderizar(mediador);
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirEdicionLinea", linea));
        var gestoresAlAbrir = GestoresParaElegir(cut);
        var otraEdicion = new ActualizarLineaWhatsAppCommand(linea.LineaId, linea.Version, null, linea.Modo,
            null, linea.MiembrosPool, "¿De qué empresa nos escribes?");
        (await mediador.Send<Result>(otraEdicion)).EsExitoso.Should().BeTrue();

        await cut.InvokeAsync(() => InvocarAsync(cut.Instance, "GuardarLineaAsync"));
        cut.Render();

        cut.Find(".modal-contenido").TextContent.Should().Contain(ConcurrenciaOptimista.Conflicto("esta línea de WhatsApp").Mensaje);
        mediador.EdicionesDeLinea.Should().HaveCount(2);

        var releida = LineasEnPantalla(cut).Should().ContainSingle().Subject;
        releida.Version.Should().Be(mediador.Lineas.Single().Version, "la lista se vuelve a leer tras el conflicto");
        GestoresParaElegir(cut).Should().NotBeSameAs(gestoresAlAbrir, "también se vuelve a leer entre quiénes se elige");
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirEdicionLinea", releida));
        await cut.InvokeAsync(() => InvocarAsync(cut.Instance, "GuardarLineaAsync"));
        cut.Render();

        cut.FindAll(".modal-contenido").Should().BeEmpty("la segunda edición parte de la versión vigente y se guarda");
        mediador.EdicionesDeLinea.Should().HaveCount(3);
        mediador.EdicionesDeLinea[^1].MensajeAutoTriage.Should().Be("¿De qué empresa nos escribes?");
    }

    [Fact]
    public async Task Guardar_dos_veces_seguidas_la_misma_linea_funciona_porque_la_segunda_parte_de_la_version_releida()
    {
        var mediador = new MediadorFalso();
        mediador.PrepararEdicionDeLinea();
        var cut = Renderizar(mediador);

        for (var i = 0; i < 2; i++)
        {
            await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirEdicionLinea", LineasEnPantalla(cut).Single()));
            var versionAnterior = mediador.Lineas.Single().Version;
            await cut.InvokeAsync(() => InvocarAsync(cut.Instance, "GuardarLineaAsync"));
            cut.Render();
            cut.FindAll(".modal-contenido").Should().BeEmpty();
            mediador.EdicionesDeLinea[^1].Version.Should().Be(versionAnterior);
            mediador.Lineas.Single().Version.Should().NotBe(versionAnterior);
            LineasEnPantalla(cut).Single().Version.Should().Be(mediador.Lineas.Single().Version);
        }

        mediador.EdicionesDeLinea.Select(e => e.Version).Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    /// <summary>Sin releer entre quiénes se elige, la línea no se puede editar con la versión nueva: guardar vuelve a dar el conflicto.</summary>
    [Fact]
    public async Task Si_tras_el_conflicto_no_se_puede_releer_entre_quienes_se_elige_la_linea_conserva_la_version_antigua()
    {
        var mediador = new MediadorFalso();
        mediador.PrepararEdicionDeLinea();
        var linea = mediador.Lineas.Single();
        var cut = Renderizar(mediador);
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirEdicionLinea", linea));
        (await mediador.Send<Result>(new ActualizarLineaWhatsAppCommand(linea.LineaId, linea.Version, null, linea.Modo,
            null, linea.MiembrosPool, "¿De qué empresa nos escribes?"))).EsExitoso.Should().BeTrue();
        mediador.FalloConsultaEmpresas = new InvalidOperationException("No hay base de datos.");

        await cut.InvokeAsync(() => InvocarAsync(cut.Instance, "GuardarLineaAsync"));
        cut.Render();

        LineasEnPantalla(cut).Should().ContainSingle().Which.Version.Should().Be(linea.Version);
        cut.Find(".modal-contenido").TextContent.Should().Contain(ConcurrenciaOptimista.Conflicto("esta línea de WhatsApp").Mensaje);
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Tono.Should().Be(TonoToast.Error);
    }

    [Fact]
    public async Task Quien_esta_en_el_reparto_y_no_en_la_lista_se_ve_y_se_puede_retirar()
    {
        var mediador = new MediadorFalso();
        mediador.PrepararEdicionDeLinea();
        var linea = mediador.Lineas.Single();
        linea.MiembrosPool.Should().NotBeEmpty("control: el directorio de la prueba está vacío");
        var cut = Renderizar(mediador);
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirEdicionLinea", linea));
        cut.Render();

        var casillas = cut.FindAll(".opcion-pool-linea input");
        casillas.Should().HaveCount(linea.MiembrosPool.Count).And.OnlyContain(c => c.HasAttribute("checked"));
        await casillas[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = false });
        await cut.InvokeAsync(() => InvocarAsync(cut.Instance, "GuardarLineaAsync"));

        mediador.EdicionesDeLinea.Should().ContainSingle().Which.MiembrosPool.Should().Equal(linea.MiembrosPool.Skip(1));
    }

    [Fact]
    public async Task El_Gestor_CAE_fijo_que_no_esta_en_la_lista_sigue_elegido_al_editar()
    {
        var mediador = new MediadorFalso();
        mediador.PrepararEdicionDeLinea();
        var fijo = Guid.NewGuid();
        var linea = mediador.Lineas.Single() with { Modo = ModoAsignacionLinea.GestorFijo, ComercialAsignadoId = fijo, MiembrosPool = [] };
        mediador.Lineas = [linea];
        var cut = Renderizar(mediador, new Dictionary<Guid, string> { [fijo] = "Ana Ruiz" });
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirEdicionLinea", linea));
        cut.Render();

        var opcion = cut.FindAll($".modal-contenido option[value='{fijo}']").Should().ContainSingle().Which;
        opcion.TextContent.Should().Be("Ana Ruiz");
        opcion.ParentElement!.GetAttribute("value").Should().Be(fijo.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_retirar_del_reparto_a_quien_no_esta_en_la_lista_sale_la_persona_de_ese_nombre(bool ordenInvertido)
    {
        var (ana, luis, oculta) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var mediador = new MediadorFalso();
        mediador.PrepararEdicionDeLinea();
        var linea = mediador.Lineas.Single() with { MiembrosPool = ordenInvertido ? [oculta, luis, ana] : [ana, luis, oculta] };
        mediador.Lineas = [linea];
        var cut = Renderizar(mediador, new Dictionary<Guid, string> { [ana] = "Ana Ruiz", [luis] = "Luis Gil" });
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirEdicionLinea", linea));
        cut.Render();

        var etiquetas = cut.FindAll(".opcion-pool-linea");
        etiquetas.Select(e => e.TextContent.Trim()).Should().Contain(["Ana Ruiz", "Luis Gil"]).And.HaveCount(3);
        await etiquetas.Single(e => e.TextContent.Trim() == "Luis Gil").QuerySelector("input")!
            .ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = false });
        await cut.InvokeAsync(() => InvocarAsync(cut.Instance, "GuardarLineaAsync"));

        mediador.EdicionesDeLinea.Should().ContainSingle().Which.MiembrosPool.Should().BeEquivalentTo([ana, oculta]);
    }

    [Fact]
    public void Dos_personas_con_el_mismo_nombre_se_eligen_por_su_correo()
    {
        var (una, otra, ana) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        CaeManager.Web.Features.Integraciones.GestorParaElegir.Listar(
                [(una, "Luis Gil", "luis@ejemplo.test"), (ana, "Ana Ruiz", "ana@ejemplo.test"), (otra, "luis gil ", "l.gil@ejemplo.test")])
            .Select(g => g.Etiqueta).Should().Equal("Luis Gil (luis@ejemplo.test)", "Ana Ruiz", "luis gil  (l.gil@ejemplo.test)");
    }

    [Fact]
    public async Task En_el_reparto_se_distinguen_dos_personas_con_el_mismo_nombre()
    {
        var (deLaLista, fuera) = (Guid.NewGuid(), Guid.NewGuid());
        var mediador = new MediadorFalso();
        mediador.PrepararEdicionDeLinea();
        var linea = mediador.Lineas.Single() with { MiembrosPool = [deLaLista, fuera] };
        mediador.Lineas = [linea];
        var cut = Renderizar(mediador, new Dictionary<Guid, string> { [fuera] = "Luis Gil" });
        typeof(Conexiones).GetField("_gestores", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(cut.Instance, new[]
            {
                new CaeManager.Web.Features.Integraciones.GestorParaElegir(deLaLista, "Luis Gil") { CorreoSiSeRepiteElNombre = "luis@ejemplo.test" },
            });
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirEdicionLinea", linea));
        cut.Render();

        cut.FindAll(".opcion-pool-linea").Select(e => e.TextContent.Trim()).Should().Equal(
            "Luis Gil (luis@ejemplo.test)", "Luis Gil (no está en la lista)");
    }

    private static object GestoresParaElegir(IRenderedComponent<Conexiones> cut) =>
        typeof(Conexiones).GetField("_gestores", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cut.Instance)!;

    /// <summary>Lo que la fila pasa a la acción de editar.</summary>
    private static IReadOnlyList<LineaWhatsAppListaDto> LineasEnPantalla(IRenderedComponent<Conexiones> cut) =>
        (IReadOnlyList<LineaWhatsAppListaDto>)typeof(Conexiones)
            .GetField("_lineas", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cut.Instance)!;

    /// <summary>El rechazo del servidor deja el modal abierto con el motivo en el aviso fijo (antes, un toast); escribir lo quita.</summary>
    [Fact]
    public async Task El_rechazo_del_servidor_al_guardar_una_linea_sale_en_el_aviso_fijo_y_escribir_lo_quita()
    {
        var rechazo = new TaskCompletionSource<Result<Guid>>();
        rechazo.SetResult(Result.Fallo<Guid>(Error.Crear("linea.duplicada", "Ya existe una línea con ese número.")));
        var mediador = new MediadorFalso { CrearLineaPendiente = rechazo };
        var cut = Renderizar(mediador);
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirAltaLinea"));
        cut.Render();
        await EscribirNombreDeLineaAsync(cut, "Línea comercial Madrid");
        cut.FindAll("[role=dialog] [role=alert]").Should().BeEmpty("control positivo: antes del intento no hay aviso");

        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Crear línea").ClickAsync(new MouseEventArgs());

        mediador.ComandosCrearLinea.Should().Be(1, "control positivo: se intentó");
        cut.FindAll("[role=dialog] [role=alert]").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Ya existe una línea con ese número.");
        cut.FindAll("[role=dialog] .modal-cuerpo [role=alert]").Should().BeEmpty("el aviso va fuera del cuerpo desplazable (D-20)");
        cut.FindAll(".modal-contenido").Should().ContainSingle("un rechazo no cierra el modal");

        await EscribirNombreDeLineaAsync(cut, "Línea comercial Bilbao");
        cut.FindAll("[role=dialog] [role=alert]").Should().BeEmpty("el motivo era del intento anterior");

        // Cualquier campo cuenta, no solo el nombre: un aviso que sobrevive a la corrección deja Escape y el clic fuera bloqueados sin motivo a la vista.
        var ediciones = new (string Campo, Func<Task> Editar)[]
        {
            ("Número de teléfono", () => cut.InvokeAsync(() => cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta!.StartsWith("Número de teléfono", StringComparison.Ordinal)).Instance.ValorChanged.InvokeAsync("+34686543364"))),
            ("Phone Number ID", () => cut.InvokeAsync(() => cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta!.StartsWith("Phone Number ID", StringComparison.Ordinal)).Instance.ValorChanged.InvokeAsync("123"))),
            ("WABA ID", () => cut.InvokeAsync(() => cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta!.StartsWith("WABA ID", StringComparison.Ordinal)).Instance.ValorChanged.InvokeAsync("456"))),
            ("Token", () => cut.InvokeAsync(() => cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta!.StartsWith("Token", StringComparison.Ordinal)).Instance.ValorChanged.InvokeAsync("EAAB"))),
            ("Mensaje automático", () => cut.InvokeAsync(() => cut.FindComponents<CampoTextarea>().Single(c => c.Instance.Etiqueta!.StartsWith("Mensaje automático", StringComparison.Ordinal)).Instance.ValorChanged.InvokeAsync("¡Hola!"))),
            ("Modo de asignación", () => cut.InvokeAsync(() => cut.FindComponents<CampoSelect>().Single(c => c.Instance.Etiqueta == "Modo de asignación").Instance.ValorChanged.InvokeAsync(nameof(ModoAsignacionLinea.PoolInbound)))),
        };
        foreach (var (campo, editar) in ediciones)
        {
            await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Crear línea").ClickAsync(new MouseEventArgs());
            cut.FindAll("[role=dialog] [role=alert]").Should().ContainSingle($"control positivo: el rechazo vuelve antes de editar «{campo}»");

            await editar();

            cut.FindAll("[role=dialog] [role=alert]").Should().BeEmpty($"editar «{campo}» retira el aviso del intento anterior");
        }
    }

    /// <summary>«Cancelar» cierra como la X (D-05): con algo escrito pregunta; sin nada, cierra.</summary>
    [Fact]
    public async Task Cancelar_en_el_modal_de_linea_con_cambios_pregunta_antes_de_descartar()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirAltaLinea"));
        cut.Render();
        await EscribirNombreDeLineaAsync(cut, "Borrador");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());

        Preguntando(cut).Should().BeTrue("Cancelar con datos escritos no los tira en silencio");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-contenido").Should().BeEmpty();

        await cut.InvokeAsync(() => Invocar(cut.Instance, "AbrirAltaLinea"));
        cut.Render();
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-contenido").Should().BeEmpty("sin cambios, Cancelar cierra directamente");
    }
}
