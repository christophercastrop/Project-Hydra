using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Tenants;

/// <summary>
/// Hallazgo N-6 de Project-Hydra-Negocio/seguridad/INFORME-AUDITORIA-2.md: la delegación se comprobaba una
/// sola vez, al emitir el token de selección, y su lectura no hace I/O a
/// propósito. Revocada la delegación, un token vivo seguía concediendo acceso
/// al ex-cliente hasta caducar.
///
/// Se prueba el middleware contra un <c>DefaultHttpContext</c> real y las
/// clases de producción, no contra dobles: lo que importa es que el token que
/// el propio sistema emite deje de valer cuando la delegación muere.
/// </summary>
public class RevalidacionClienteActivoTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly IDataProtectionProvider _protector = new EphemeralDataProtectionProvider();
    private readonly Guid _consultora = Guid.NewGuid();
    private readonly Guid _clienteDelegante = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private Guid _delegacionId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var delegacion = new DelegacionTenant(_consultora, _clienteDelegante);
        contexto.DelegacionesTenant.Add(delegacion);
        contexto.AsignacionesOperadorDelegadoConRevocadas.Add(
            new AsignacionOperadorDelegado(delegacion.Id, _usuario, "GestorCae"));

        await contexto.SaveChangesAsync();
        _delegacionId = delegacion.Id;
    }

    public async Task DisposeAsync()
    {
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Con_la_delegacion_activa_la_seleccion_sobrevive()
    {
        await using var contexto = CrearContexto();
        var (httpContext, seleccion) = PrepararPeticionConTokenValido();

        await EjecutarMiddlewareAsync(httpContext, seleccion, contexto);

        seleccion.TenantIdSeleccionado.Should().Be(_clienteDelegante);
        CabeceraDeBorradoDeCookie(httpContext).Should().BeNull();
    }

    [Fact]
    public async Task Revocada_la_delegacion_la_seleccion_deja_de_valer_en_la_misma_peticion()
    {
        await RevocarDelegacionAsync();

        await using var contexto = CrearContexto();
        var (httpContext, seleccion) = PrepararPeticionConTokenValido();

        await EjecutarMiddlewareAsync(httpContext, seleccion, contexto);

        // En la misma petición, no en la siguiente: borrar la cookie de la
        // respuesta no basta porque Request.Cookies sigue trayéndola.
        seleccion.TenantIdSeleccionado.Should().BeNull();
        CabeceraDeBorradoDeCookie(httpContext).Should().NotBeNull();
    }

    [Fact]
    public async Task Retirado_el_operador_su_seleccion_deja_de_valer_aunque_la_delegacion_siga_activa()
    {
        await using (var contextoRetirada = CrearContexto())
        {
            var asignacion = await contextoRetirada.AsignacionesOperadorDelegado.FirstAsync(a => a.UsuarioId == _usuario);
            contextoRetirada.AsignacionesOperadorDelegadoConRevocadas.Remove(asignacion);
            await contextoRetirada.SaveChangesAsync();
        }

        await using var contexto = CrearContexto();
        var (httpContext, seleccion) = PrepararPeticionConTokenValido();

        await EjecutarMiddlewareAsync(httpContext, seleccion, contexto);

        seleccion.TenantIdSeleccionado.Should().BeNull();
    }

    [Fact]
    public async Task Una_ventana_de_soporte_caducada_corta_el_acceso_sin_que_nadie_la_revoque()
    {
        // La delegación sigue con Activa = true: lo que venció es la ventana.
        // Si la caducidad no se comprobara en cada petición, el operador de
        // soporte conservaría el acceso hasta que alguien se acordara de
        // cerrarlo a mano — que es justo lo que la ventana evita.
        await using (var contextoVencer = CrearContexto())
        {
            // Se sitúa la caducidad en el pasado, que es lo que habría hecho
            // el paso del tiempo sobre una ventana abierta.
            var delegacion = await contextoVencer.DelegacionesTenant.FirstAsync(d => d.Id == _delegacionId);
            contextoVencer.Entry(delegacion).Property(nameof(DelegacionTenant.ExpiraEnUtc))
                .CurrentValue = DateTime.UtcNow.AddMinutes(-1);
            await contextoVencer.SaveChangesAsync();
        }

        await using var contexto = CrearContexto();
        var (httpContext, seleccion) = PrepararPeticionConTokenValido();

        await EjecutarMiddlewareAsync(httpContext, seleccion, contexto);

        seleccion.TenantIdSeleccionado.Should().BeNull();
        CabeceraDeBorradoDeCookie(httpContext).Should().NotBeNull();
    }

    // El aviso que ve quien pierde la selección: solo se habla de «ventana de
    // soporte» cuando de verdad lo fue. Es información de UI (el acceso ya lo
    // decidió la revalidación, y estos casos pasan todos por ella).

    [Fact]
    public async Task Al_caducar_una_ventana_de_soporte_el_aviso_dice_que_la_ventana_termino()
    {
        // Un usuario de soporte cuya única delegación hacia el tenant es la ventana.
        await RetirarLaAsignacionOrdinariaAsync();
        await AbrirVentanaDeSoporteAsync(TimeSpan.FromMinutes(-1));

        var httpContext = await RevalidarConSeleccionAsync();

        httpContext.Items[AvisoFinDeAcceso.ClaveItems].Should().Be(MotivoFinDeAcceso.VentanaDeSoporte);
    }

    [Fact]
    public async Task Al_revocar_una_delegacion_ordinaria_el_aviso_no_habla_de_ventana_de_soporte()
    {
        await RevocarDelegacionAsync();

        var httpContext = await RevalidarConSeleccionAsync();

        httpContext.Items[AvisoFinDeAcceso.ClaveItems].Should().Be(MotivoFinDeAcceso.AccesoNoVigente);
    }

    [Fact]
    public async Task Con_delegacion_de_soporte_y_ordinaria_a_la_vez_no_se_atribuye_la_baja_a_la_ventana()
    {
        // Caso del hallazgo de Codex: la selección heredada no recuerda qué
        // delegación la abrió; con las dos presentes, «terminó la ventana»
        // podría ser falso, así que el texto es el general.
        await AbrirVentanaDeSoporteAsync(TimeSpan.FromMinutes(-1));
        await RevocarDelegacionAsync();

        var httpContext = await RevalidarConSeleccionAsync();

        httpContext.Items[AvisoFinDeAcceso.ClaveItems].Should().Be(MotivoFinDeAcceso.AccesoNoVigente);
    }

    [Fact]
    public async Task Con_la_seleccion_vigente_no_se_deja_aviso()
    {
        var httpContext = await RevalidarConSeleccionAsync();

        httpContext.Items.ContainsKey(AvisoFinDeAcceso.ClaveItems).Should().BeFalse();
    }

    /// <summary>
    /// La carrera del CI de main de 83005ee3 (2026-09-24): caducada la ventana,
    /// una petición de fondo de la página abierta llegó antes que la recarga,
    /// retiró la selección y borró la cookie; la página siguiente ya no tenía
    /// nada que revalidar y salió «Acceso denegado» sin decir por qué.
    ///
    /// <para>
    /// Un asset de <c>MapStaticAssets</c> (<c>/js/trazaSoporte.js</c> con su
    /// <c>StaticAssetDescriptor</c>) ya no llega a esta rama: no revalida y deja la
    /// selección intacta para la siguiente petición (R-05, ver
    /// <c>RevalidacionClienteActivoMiddlewareEstaticosTests</c> en Web.Tests). Aquí
    /// quedan las peticiones de fondo que no son assets: las de Blazor y una descarga.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData("/_blazor/initializers")]
    [InlineData("/documentos/8f3c1e2a-0000-0000-0000-000000000001/archivo")]
    public async Task Una_peticion_sin_pagina_retira_la_seleccion_pero_deja_el_aviso_a_la_siguiente_pagina(string ruta)
    {
        await RetirarLaAsignacionOrdinariaAsync();
        await AbrirVentanaDeSoporteAsync(TimeSpan.FromMinutes(-1));

        await using (var contextoFondo = CrearContexto())
        {
            var (fondo, seleccionFondo) = PrepararPeticionConTokenValido(pidePagina: false);
            fondo.Request.Path = ruta;

            await EjecutarMiddlewareAsync(fondo, seleccionFondo, contextoFondo);

            // El acceso no espera a la página: en esta misma petición ya no hay selección.
            seleccionFondo.TenantIdSeleccionado.Should().BeNull();
            CabeceraDeBorradoDeCookie(fondo).Should().BeNull("la cookie la retira la página que puede contarlo");
            fondo.Items.Should().NotContainKey(AvisoFinDeAcceso.ClaveItems);
        }

        // La página siguiente trae todavía la cookie: vuelve a revalidar, la retira y avisa.
        await using var contexto = CrearContexto();
        var (pagina, seleccion) = PrepararPeticionConTokenValido();

        await EjecutarMiddlewareAsync(pagina, seleccion, contexto);

        seleccion.TenantIdSeleccionado.Should().BeNull();
        CabeceraDeBorradoDeCookie(pagina).Should().NotBeNull();
        pagina.Items[AvisoFinDeAcceso.ClaveItems].Should().Be(MotivoFinDeAcceso.VentanaDeSoporte);
    }

    [Fact]
    public void La_navegacion_mejorada_de_Blazor_cuenta_como_pagina()
    {
        var peticion = new DefaultHttpContext().Request;
        peticion.Path = "/clientes";
        peticion.Headers.Accept = "text/html; blazor-enhanced-nav=on";

        RevalidacionClienteActivoMiddleware.PuedePintarElAviso(peticion).Should().BeTrue();
    }

    /// <summary>
    /// Cuando el navegador dice qué va a hacer con la respuesta, eso manda
    /// sobre <c>Accept</c>: un <c>fetch</c> de fondo que pide HTML no pinta
    /// página, y gastaría el aviso igual que <c>/_blazor/initializers</c>.
    /// </summary>
    [Theory]
    [InlineData("document", "text/html,application/xhtml+xml", true)]
    [InlineData("empty", "text/html", false)]
    [InlineData("iframe", "text/html", false)]
    [InlineData("empty", "text/html; blazor-enhanced-nav=on", true)]
    public void Sec_Fetch_Dest_decide_si_la_peticion_pinta_pagina(string destino, string aceptados, bool pintaPagina)
    {
        var peticion = new DefaultHttpContext().Request;
        peticion.Path = "/clientes";
        peticion.Headers.Accept = aceptados;
        peticion.Headers["Sec-Fetch-Dest"] = destino;

        RevalidacionClienteActivoMiddleware.PuedePintarElAviso(peticion).Should().Be(pintaPagina);
    }

    private async Task RetirarLaAsignacionOrdinariaAsync()
    {
        await using var contexto = CrearContexto();
        var asignacion = await contexto.AsignacionesOperadorDelegado.FirstAsync(a => a.UsuarioId == _usuario);
        contexto.AsignacionesOperadorDelegadoConRevocadas.Remove(asignacion);
        await contexto.SaveChangesAsync();
    }

    /// <summary>Abre una ventana de soporte que termina dentro de <paramref name="hastaExpirar"/> (negativo: ya vencida).</summary>
    private async Task AbrirVentanaDeSoporteAsync(TimeSpan hastaExpirar)
    {
        await using var contexto = CrearContexto();
        var ahora = DateTime.UtcNow;

        var ventana = DelegacionTenant.ParaSoporte(_consultora, _clienteDelegante);
        ventana.ActivarParaSoporte("prueba", ahora + hastaExpirar, ahora.AddHours(-1));
        contexto.DelegacionesTenant.Add(ventana);
        contexto.AsignacionesOperadorDelegadoConRevocadas.Add(new AsignacionOperadorDelegado(ventana.Id, _usuario, "GestorCae"));
        await contexto.SaveChangesAsync();
    }

    // La fecha que el circuito usa para avisar de que la ventana va a terminar.
    // Solo cuenta cuando esa ventana es todo el acceso del usuario a ese tenant.

    [Fact]
    public async Task La_expiracion_que_ve_el_circuito_es_la_de_la_ventana_si_es_su_unico_acceso()
    {
        await RetirarLaAsignacionOrdinariaAsync();
        await AbrirVentanaDeSoporteAsync(TimeSpan.FromMinutes(30));

        var expira = await ExpiracionQueVeElCircuitoAsync();

        expira.Should().NotBeNull();
        expira!.Value.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(30), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Con_acceso_ordinario_ademas_de_la_ventana_el_circuito_no_recibe_fecha_de_fin()
    {
        // Hallazgo de Codex: la selección seguiría viva por el acceso ordinario
        // cuando la ventana vence, y avisar «terminó» sería falso.
        await AbrirVentanaDeSoporteAsync(TimeSpan.FromMinutes(30));

        (await ExpiracionQueVeElCircuitoAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Con_varias_ventanas_activas_manda_la_que_termina_mas_tarde()
    {
        await RetirarLaAsignacionOrdinariaAsync();
        await AbrirVentanaDeSoporteAsync(TimeSpan.FromMinutes(5));
        await AbrirVentanaDeSoporteAsync(TimeSpan.FromMinutes(30));

        var expira = await ExpiracionQueVeElCircuitoAsync();

        expira!.Value.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(30), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Si_la_seleccion_la_sostiene_una_asignacion_de_operacion_la_ventana_no_da_fecha_de_fin()
    {
        // Tercera ronda de Codex: la ventana existe, pero la selección no viene de ella.
        await RetirarLaAsignacionOrdinariaAsync();
        await AbrirVentanaDeSoporteAsync(TimeSpan.FromMinutes(30));

        (await ExpiracionQueVeElCircuitoAsync(asignacionOperacionId: Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task Sin_ventana_de_soporte_el_circuito_no_recibe_fecha_de_fin()
    {
        (await ExpiracionQueVeElCircuitoAsync()).Should().BeNull();
    }

    private async Task<DateTime?> ExpiracionQueVeElCircuitoAsync(Guid? asignacionOperacionId = null)
    {
        await using var contexto = CrearContexto();
        var (_, seleccion) = PrepararPeticionConTokenValido(asignacionOperacionId);

        var traza = new TrazaSoporteService(
            seleccion, new CurrentUserServiceParaMiddlewareFalso(_usuario, _consultora), contexto,
            repositorio: null!, unitOfWork: null!, new PuertaAccesoDatos());

        return await traza.ObtenerExpiracionAsync();
    }

    private async Task<DefaultHttpContext> RevalidarConSeleccionAsync()
    {
        await using var contexto = CrearContexto();
        var (httpContext, seleccion) = PrepararPeticionConTokenValido();

        await EjecutarMiddlewareAsync(httpContext, seleccion, contexto);

        return httpContext;
    }

    /// <summary>
    /// REC-136: la rama `else` de <see cref="RevalidacionClienteActivoMiddleware"/>
    /// (cookie presente, token que no resuelve a ningún tenant) borraba la cookie
    /// sin dejar ninguna traza — indistinguible en un artefacto de CI de la rama
    /// `!sigueAutorizado`, que sí avisaba desde REC-110. Este test comprueba que
    /// las dos rutas, aunque comparten el mismo efecto observable (cookie
    /// borrada), quedan cada una con su propio aviso, con textos distintos.
    /// </summary>
    [Fact]
    public async Task La_rama_else_deja_traza_distinguible_de_la_rama_de_revalidacion_fallida()
    {
        // Rama else: el valor de la cookie no es un token protegido válido, así
        // que TenantIdSeleccionado nunca resuelve a un tenant y no llega a
        // intentarse ninguna revalidación.
        var loggerElse = new LoggerCapturador<RevalidacionClienteActivoMiddleware>();
        await using (var contextoElse = CrearContexto())
        {
            var httpContextElse = new DefaultHttpContext { User = UsuarioAutenticado(_usuario) };
            httpContextElse.Request.Headers.Cookie = $"{ClienteActivoSeleccionado.NombreCookie}=valor-no-valido";
            var seleccionElse = new ClienteActivoSeleccionado(new HttpContextAccessorFalso(httpContextElse), _protector);

            var middlewareElse = new RevalidacionClienteActivoMiddleware(_ => Task.CompletedTask);
            await middlewareElse.InvokeAsync(
                httpContextElse, seleccionElse, new CurrentUserServiceParaMiddlewareFalso(_usuario, _consultora),
                contextoElse, (IOperacionesQueryContext)contextoElse, SinSesionPrivilegiada, loggerElse);

            seleccionElse.TenantIdSeleccionado.Should().BeNull();
            CabeceraDeBorradoDeCookie(httpContextElse).Should().NotBeNull();
        }

        // Rama !sigueAutorizado: token válido, pero la delegación ya no está
        // viva. Mismo efecto observable (cookie borrada), motivo distinto.
        await RevocarDelegacionAsync();
        var loggerRevalidacion = new LoggerCapturador<RevalidacionClienteActivoMiddleware>();
        await using (var contextoRevalidacion = CrearContexto())
        {
            var (httpContextRevalidacion, seleccionRevalidacion) = PrepararPeticionConTokenValido();
            var middlewareRevalidacion = new RevalidacionClienteActivoMiddleware(_ => Task.CompletedTask);
            await middlewareRevalidacion.InvokeAsync(
                httpContextRevalidacion, seleccionRevalidacion, new CurrentUserServiceParaMiddlewareFalso(_usuario, _consultora),
                contextoRevalidacion, (IOperacionesQueryContext)contextoRevalidacion, SinSesionPrivilegiada,
                loggerRevalidacion);

            seleccionRevalidacion.TenantIdSeleccionado.Should().BeNull();
            CabeceraDeBorradoDeCookie(httpContextRevalidacion).Should().NotBeNull();
        }

        loggerElse.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning);
        loggerRevalidacion.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning);

        var mensajeElse = loggerElse.Entradas[0].Mensaje;
        var mensajeRevalidacion = loggerRevalidacion.Entradas[0].Mensaje;

        mensajeElse.Should().NotBe(mensajeRevalidacion);
        mensajeElse.Should().Contain("no resolvió a ningún tenant");
        mensajeRevalidacion.Should().Contain("Tenant seleccionado");
    }

    [Fact]
    public async Task Sin_cookie_de_seleccion_el_middleware_no_consulta_nada()
    {
        // El caso de todo usuario que no es Operador Delegado: coste cero.
        // dbContext a null lo demuestra — si el middleware lo tocara, saltaría.
        var httpContext = new DefaultHttpContext { User = UsuarioAutenticado(_usuario) };
        var seleccion = new ClienteActivoSeleccionado(new HttpContextAccessorFalso(httpContext), _protector);

        var siguienteFueLlamado = false;
        var middleware = new RevalidacionClienteActivoMiddleware(_ =>
        {
            siguienteFueLlamado = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(
            httpContext, seleccion, new CurrentUserServiceParaMiddlewareFalso(_usuario, _consultora),
            dbContext: null!, operacionesContext: null!, SinSesionPrivilegiada,
            NullLogger<RevalidacionClienteActivoMiddleware>.Instance);

        siguienteFueLlamado.Should().BeTrue();
    }

    /// <summary>
    /// REC-189bis, medido en el E2E local (log de WebAppFixture, 2026-09-22): un
    /// cliente que se va a mitad de la revalidación (navega, cierra la pestaña, el
    /// circuito de Blazor se desconecta) hacía que la <c>OperationCanceledException</c>
    /// de <see cref="ITenantsQueryContext"/>/<see cref="IOperacionesQueryContext"/>
    /// subiera cruda y se registrara como un 500 real: exactamente lo que
    /// <c>Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware</c> ya evita en
    /// producción (responde 499, no invoca el manejador de errores), pero solo cuando
    /// <c>UseExceptionHandler</c> está registrado —es decir, nunca en Development,
    /// que es donde corre este mismo fixture.
    /// </summary>
    [Fact]
    public async Task Peticion_abortada_durante_la_revalidacion_se_registra_como_abortada_no_como_error()
    {
        await using var contexto = CrearContexto();
        var (httpContext, seleccion) = PrepararPeticionConTokenValido();

        // Simula el cliente que ya se fue: el único CancellationToken que llega a
        // las consultas de la revalidación es contexto.RequestAborted (ver
        // SigueAutorizadoAsync), así que cancelarlo de antemano es determinista —no
        // hace falta una carrera real contra el tiempo. Hueco declarado (revisión
        // puente, 2026-09-23): esto prueba el tipo de excepción y el guard, no la
        // cancelación real de Npgsql a mitad de una consulta en vuelo —un token ya
        // cancelado hace que AnyAsync falle antes de abrir el socket, un camino de
        // código distinto del medido en el E2E real. Ese camino ya está cubierto
        // por la investigación de decompilación citada arriba, no por este test.
        httpContext.RequestAborted = new CancellationToken(canceled: true);

        // Hallazgo de Codex (2026-09-23): UseStatusCodePagesWithReExecute está
        // registrado antes que este middleware y reejecutaría el pipeline entero
        // para cualquier 4xx/5xx sin cuerpo —499 incluido—, reentrando aquí con el
        // mismo RequestAborted ya cancelado y duplicando este mismo registro. La
        // única guarda real es que el middleware apague la característica.
        var statusCodePagesFeature = new StatusCodePagesFeatureFalsa();
        httpContext.Features.Set<IStatusCodePagesFeature>(statusCodePagesFeature);

        var logger = new LoggerCapturador<RevalidacionClienteActivoMiddleware>();
        var siguienteFueLlamado = false;
        var middleware = new RevalidacionClienteActivoMiddleware(_ =>
        {
            siguienteFueLlamado = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(
            httpContext, seleccion, new CurrentUserServiceParaMiddlewareFalso(_usuario, _consultora),
            contexto, (IOperacionesQueryContext)contexto, SinSesionPrivilegiada, logger);

        // No es un fallo de autorización: el token seguía siendo válido, solo que el
        // cliente no estaba para recibir la respuesta. No se borra la cookie ni se
        // invalida la selección por algo que el cliente no decidió.
        seleccion.TenantIdSeleccionado.Should().Be(_clienteDelegante);
        CabeceraDeBorradoDeCookie(httpContext).Should().BeNull();
        siguienteFueLlamado.Should().BeFalse("no hay nadie al otro lado a quien seguir sirviendo");
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status499ClientClosedRequest);
        statusCodePagesFeature.Enabled.Should().BeFalse(
            "sin esto UseStatusCodePagesWithReExecute reejecutaría el pipeline hacia /not-found con el mismo "
            + "RequestAborted ya cancelado, reentrando en este middleware y duplicando el registro");

        logger.Entradas.Should().ContainSingle();
        logger.Entradas[0].Nivel.Should().Be(LogLevel.Information,
            "una petición abortada por el cliente no es un error del servidor, pero debe quedar registrada, no en silencio");
    }

    /// <summary>
    /// Cierra el hueco declarado del guard: una OperationCanceledException que NO
    /// viene de contexto.RequestAborted (p. ej. un timeout de comando, o cualquier
    /// otra cancelación ajena al cliente) debe seguir subiendo como el error que
    /// es, no tratarse como aborto de cliente. httpContext.RequestAborted se deja
    /// SIN cancelar a propósito: así el "when" del guard es falso y el catch no
    /// debe atrapar nada (revisión puente, 2026-09-23).
    /// </summary>
    [Fact]
    public async Task Cancelacion_ajena_al_cliente_durante_la_revalidacion_sigue_propagando_como_error()
    {
        await using var contexto = CrearContexto();

        var token = ClienteActivoSeleccionado.Proteger(
            _protector, _usuario, _clienteDelegante, asignacionOperacionId: null, sesionPrivilegiadaId: Guid.NewGuid());
        var httpContext = new DefaultHttpContext { User = UsuarioAutenticado(_usuario) };
        httpContext.Request.Headers.Cookie = $"{ClienteActivoSeleccionado.NombreCookie}={token}";
        var seleccion = new ClienteActivoSeleccionado(new HttpContextAccessorFalso(httpContext), _protector);

        var middleware = new RevalidacionClienteActivoMiddleware(_ => Task.CompletedTask);

        var accion = () => middleware.InvokeAsync(
            httpContext, seleccion, new CurrentUserServiceParaMiddlewareFalso(_usuario, _consultora),
            contexto, (IOperacionesQueryContext)contexto, new SesionPrivilegiadaActualQueLanzaCancelacionAjena(),
            NullLogger<RevalidacionClienteActivoMiddleware>.Instance);

        await accion.Should().ThrowAsync<OperationCanceledException>(
            "una cancelación que no es RequestAborted no es un aborto de cliente");
    }

    /// <summary>
    /// El segundo catch del middleware —el de <c>EsVentanaDeSoporteAsync</c>— no
    /// lo alcanzaba ningún test: el de arriba cancela el token de antemano, así
    /// que la excepción salta ya en <c>SigueAutorizadoAsync</c>. Aquí la
    /// revalidación termina y dice que no (delegación revocada), y el cliente se
    /// va justo después, en la consulta que solo elige el texto del aviso. La
    /// decisión de autorización ya está tomada: la selección tiene que quedar
    /// invalidada y la cookie borrada en esta misma petición, no en la
    /// siguiente (revisión puente de la PR #822, 2026-09-23).
    /// </summary>
    [Fact]
    public async Task Peticion_abortada_tras_denegar_la_revalidacion_invalida_igualmente_la_seleccion()
    {
        await RevocarDelegacionAsync();

        await using var contexto = CrearContexto();
        var (httpContext, seleccion) = PrepararPeticionConTokenValido();

        // Vía heredada: la primera lectura del usuario es la de SigueAutorizadoAsync
        // y la segunda la de EsVentanaDeSoporteAsync, justo antes de su consulta. Se
        // cancela ahí, y no de antemano, para que la primera consulta llegue a
        // responder que la delegación ya no autoriza.
        using var abortoDelCliente = new CancellationTokenSource();
        httpContext.RequestAborted = abortoDelCliente.Token;
        var currentUserService = new CurrentUserServiceQueCancelaEnLaLectura(_usuario, abortoDelCliente, lecturaQueCancela: 2, _consultora);

        var logger = new LoggerCapturador<RevalidacionClienteActivoMiddleware>();
        var siguienteFueLlamado = false;
        var middleware = new RevalidacionClienteActivoMiddleware(_ =>
        {
            siguienteFueLlamado = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(
            httpContext, seleccion, currentUserService,
            contexto, (IOperacionesQueryContext)contexto, SinSesionPrivilegiada, logger);

        currentUserService.Lecturas.Should().Be(2, "la cancelación tiene que llegar en EsVentanaDeSoporteAsync, no antes");
        seleccion.TenantIdSeleccionado.Should().BeNull("la revalidación ya había denegado la selección");
        CabeceraDeBorradoDeCookie(httpContext).Should().NotBeNull();
        siguienteFueLlamado.Should().BeFalse("no hay nadie al otro lado a quien seguir sirviendo");
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status499ClientClosedRequest);
        httpContext.Items.Should().NotContainKey(AvisoFinDeAcceso.ClaveItems);

        logger.Entradas.Select(e => e.Nivel).Should().Equal(LogLevel.Warning, LogLevel.Information);
        logger.Entradas[1].Mensaje.Should().Contain("abortada");
    }

    /// <summary>
    /// Cancela el token de la petición en la lectura del usuario que se le pida,
    /// para simular un cliente que se va en un punto concreto del middleware.
    /// </summary>
    private sealed class CurrentUserServiceQueCancelaEnLaLectura(
        Guid usuarioId, CancellationTokenSource abortoDelCliente, int lecturaQueCancela, Guid? tenantOrigenId = null) : ICurrentUserService
    {
        public int Lecturas { get; private set; }

        public Task<Guid?> ObtenerUsuarioActualIdAsync()
        {
            if (++Lecturas == lecturaQueCancela)
                abortoDelCliente.Cancel();

            return Task.FromResult<Guid?>(usuarioId);
        }

        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");

        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();

        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(tenantOrigenId);

        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    // Estos tests son de plano 2 y de la vía heredada: ninguno abre una sesión
    // privilegiada, así que el resolutor de plano 3 devuelve null sin consultar.
    private static readonly ISesionPrivilegiadaActual SinSesionPrivilegiada = new SesionPrivilegiadaActualFalsa();

    private sealed class SesionPrivilegiadaActualFalsa : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    /// <summary>
    /// El doble de arriba nunca abre sesión; este simula una cancelación que no
    /// tiene nada que ver con el cliente que se fue —el mismo sabor de excepción,
    /// una fuente distinta— para probar que el guard no la confunde con la otra.
    /// Lanza en los dos métodos: el middleware revalida con RevalidarAsync (Z2-1),
    /// y un doble que solo lanzara en ObtenerAsync dejaría de ejercitar el guard.
    /// </summary>
    private sealed class SesionPrivilegiadaActualQueLanzaCancelacionAjena : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            throw new OperationCanceledException("cancelación ajena al cliente, p. ej. un timeout de comando");

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            throw new OperationCanceledException("cancelación ajena al cliente, p. ej. un timeout de comando");
    }

    /// <summary>
    /// Doble mínimo de la característica real de framework
    /// (<c>Microsoft.AspNetCore.Diagnostics.StatusCodePagesFeature</c>, interna al
    /// framework): solo necesita exponer <see cref="Enabled"/> para que el test
    /// compruebe que el middleware la apaga tras un aborto.
    /// </summary>
    private sealed class StatusCodePagesFeatureFalsa : IStatusCodePagesFeature
    {
        public bool Enabled { get; set; } = true;
    }

    private async Task RevocarDelegacionAsync()
    {
        await using var contexto = CrearContexto();
        var delegacion = await contexto.DelegacionesTenant.FirstAsync(d => d.Id == _delegacionId);
        delegacion.Desactivar();
        await contexto.SaveChangesAsync();
    }

    /// <summary>
    /// Token emitido por la propia clase de producción, no uno inventado: si
    /// el formato cambia, el test cambia con él.
    /// </summary>
    private (DefaultHttpContext, ClienteActivoSeleccionado) PrepararPeticionConTokenValido(
        Guid? asignacionOperacionId = null, bool pidePagina = true)
    {
        var token = ClienteActivoSeleccionado.Proteger(_protector, _usuario, _clienteDelegante, asignacionOperacionId);

        var httpContext = new DefaultHttpContext { User = UsuarioAutenticado(_usuario) };
        httpContext.Request.Headers.Cookie = $"{ClienteActivoSeleccionado.NombreCookie}={token}";
        // Las cabeceras reales de cada caso: la de una navegación del navegador
        // y la de fetch('/_blazor/initializers'), la petición que ganó la
        // carrera en el CI de main de 83005ee3.
        if (pidePagina)
        {
            httpContext.Request.Path = "/acceso-denegado";
            httpContext.Request.Headers.Accept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
        }
        else
        {
            httpContext.Request.Path = "/_blazor/initializers";
            httpContext.Request.Headers.Accept = "*/*";
        }

        return (httpContext, new ClienteActivoSeleccionado(new HttpContextAccessorFalso(httpContext), _protector));
    }

    private async Task EjecutarMiddlewareAsync(
        DefaultHttpContext httpContext, IClienteActivoSeleccionado seleccion, ITenantsQueryContext contexto)
    {
        var middleware = new RevalidacionClienteActivoMiddleware(_ => Task.CompletedTask);
        // Estos tests ejercitan la vía heredada (el token no lleva operación),
        // así que el contexto de operaciones no llega a consultarse. Se pasa el
        // mismo DbContext, que implementa las dos interfaces.
        await middleware.InvokeAsync(
            httpContext, seleccion, new CurrentUserServiceParaMiddlewareFalso(_usuario, _consultora),
            contexto, (IOperacionesQueryContext)contexto, SinSesionPrivilegiada,
            NullLogger<RevalidacionClienteActivoMiddleware>.Instance);
    }

    private static string? CabeceraDeBorradoDeCookie(DefaultHttpContext httpContext) =>
        httpContext.Response.Headers.SetCookie
            .FirstOrDefault(c => c is not null && c.Contains(ClienteActivoSeleccionado.NombreCookie));

    private static ClaimsPrincipal UsuarioAutenticado(Guid usuarioId) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, usuarioId.ToString())], "prueba"));

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _clienteDelegante };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    /// <summary>
    /// Captura los avisos emitidos por el middleware, para poder comprobar por
    /// texto que dos ramas que borran la misma cookie dejan trazas distintas
    /// (REC-136) — <c>NullLogger</c>, usado en el resto de este fichero, no
    /// permite esa comprobación porque descarta el mensaje.
    /// </summary>
    private sealed class LoggerCapturador<T> : ILogger<T>
    {
        public List<(LogLevel Nivel, string Mensaje)> Entradas { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entradas.Add((logLevel, formatter(state, exception)));
    }

    private sealed class HttpContextAccessorFalso(HttpContext contexto) : IHttpContextAccessor
    {
        public HttpContext? HttpContext
        {
            get => contexto;
            set => throw new NotSupportedException();
        }
    }

    private sealed class CurrentUserServiceParaMiddlewareFalso(Guid usuarioId, Guid? tenantOrigenId = null) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(usuarioId);

        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");

        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(tenantOrigenId);

        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
