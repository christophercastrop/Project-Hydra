using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Inbound.Validacion;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// <see cref="AplicacionDecisionesInboundHostedService"/> con la composición de la aplicación: usuario, alcance, autorización,
/// comportamientos de MediatR, interceptores y almacén de producción, bajo <c>cae_app_runtime</c> y RLS. Nadie tiene la
/// validación abierta: no hay petición ni circuito.
/// </summary>
public partial class EvidenciasInboundBajoRuntimeTests
{
    private static readonly TimeSpan PlazoDelServidor =
        VeredictoInbound.VentanaDeshacer + AplicacionDecisionesInboundHostedService.Margen + TimeSpan.FromSeconds(1);

    [Fact]
    public async Task El_servidor_aplica_la_decision_vencida_con_la_autoridad_de_quien_la_tomo_y_la_audita_como_Sistema()
    {
        await DarCarteraAsync();
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance()).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await using var aplicacion = AplicacionSinSesion(TimeProvider.System);
        using var servicio = Servicio(aplicacion);
        var accesosAntes = (await AccesosEnElTenantPropietarioAsync()).Count(a => a.UsuarioId == _usuarioLector);

        await servicio.ProcesarAsync(CancellationToken.None);
        (await DecisionAsync(alta.Valor)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "el plazo de Deshacer sigue abierto");

        // El disparador contrasta el alta de la evidencia con el reloj de la base.
        await Task.Delay(PlazoDelServidor);
        await servicio.ProcesarAsync(CancellationToken.None);
        await servicio.ProcesarAsync(CancellationToken.None);

        var decision = await DecisionAsync(alta.Valor);
        decision.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        await using var lectura = Contexto(_lector.Id);
        var evidencia = await lectura.EvidenciasInbound.SingleAsync(e => e.DocumentoOrigenId == _formacion);
        (evidencia.Id, evidencia.Estado).Should().Be((decision.EvidenciaId!.Value, EstadoEvidenciaInbound.Aceptada));
        var auditoria = await lectura.RegistrosAuditoria.SingleAsync(r => r.EntidadId == evidencia.Id);
        (auditoria.TipoActor, auditoria.ActorRealUsuarioId).Should().Be((TipoActorAuditoria.Sistema, (Guid?)_usuarioLector));
        (await AccesosEnElTenantPropietarioAsync()).Count(a => a.UsuarioId == _usuarioLector).Should().BeGreaterThan(accesosAntes,
            "la lectura del original queda a nombre de quien decidió");
    }

    /// <summary>
    /// Lo que cambió entre decidir y aplicar se comprueba al aplicar. «Sin cambios» es el control: los mismos pasos y el mismo
    /// reloj, y se aplica.
    /// </summary>
    [Theory]
    [InlineData("sin cambios", true)]
    [InlineData("sin cartera", false)]
    [InlineData("cuenta desactivada", false)]
    [InlineData("rol de solo lectura", false)]
    [InlineData("lectura revocada", false)]
    [InlineData("lectura revocada, un día después", false)]
    [InlineData("rechazo", false)]
    public async Task El_servidor_solo_aplica_lo_que_quien_decidio_todavia_podria_aplicar(string caso, bool seAplica)
    {
        if (caso != "sin cartera")
            await DarCarteraAsync();
        // Un día después, lo que ya no se lista se cierra. Sin autorización tampoco se lista, pero puede volver: no se cierra.
        var espera = PlazoDelServidor
            + (caso == "lectura revocada, un día después" ? RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal : TimeSpan.Zero);
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await reloj.AvanzarAsync(-espera);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal,
            caso == "rechazo" ? new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee.") : null), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(espera);
        await using (var cambio = Contexto(_lector.Id))
        {
            if (caso == "cuenta desactivada")
                (await cambio.Users.SingleAsync(u => u.Id == _usuarioLector)).Desactivar();
            if (caso == "rol de solo lectura")
            {
                cambio.UserRoles.RemoveRange(await cambio.UserRoles.Where(r => r.UserId == _usuarioLector).ToListAsync());
                cambio.UserRoles.Add(new() { UserId = _usuarioLector, RoleId = await cambio.Roles.Where(r => r.Name == "Consulta").Select(r => r.Id).SingleAsync() });
            }
            await cambio.SaveChangesAsync();
        }
        if (caso.StartsWith("lectura revocada", StringComparison.Ordinal))
        {
            await using var propietario = Contexto(_contratista.Id, _usuarioContratista);
            (await propietario.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento)).Revocar(_usuarioContratista, DateTime.UtcNow);
            await propietario.SaveChangesAsync();
        }
        await using var aplicacion = AplicacionSinSesion(reloj);
        using var servicio = Servicio(aplicacion);

        await servicio.ProcesarAsync(CancellationToken.None);

        (await DecisionAsync(alta.Valor)).Estado.Should().Be(seAplica ? EstadoVeredictoInbound.Materializado : EstadoVeredictoInbound.EnVentana);
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.AnyAsync()).Should().Be(seAplica);
    }

    [Fact]
    public async Task El_servidor_y_la_pantalla_a_la_vez_dejan_una_sola_evidencia()
    {
        await DarCarteraAsync();
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await reloj.AvanzarAsync(-PlazoDelServidor);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(PlazoDelServidor);
        await using var aplicacion = AplicacionSinSesion(reloj);
        using var servicio = Servicio(aplicacion);
        var pausa = new PausaAntesDelCommit();
        await using var pantalla = Contexto(_lector.Id, _usuarioLector, extra: pausa);

        var desdeLaPantalla = CrearMaterializacion(pantalla, pantalla, reloj)
            .Handle(new MaterializarVeredictosInboundCommand(alta.Valor), CancellationToken.None);
        Task? desdeElServidor = null;
        try
        {
            await Task.WhenAny(desdeLaPantalla, pausa.Alcanzada.Task).WaitAsync(TimeSpan.FromSeconds(30));
            desdeLaPantalla.IsCompleted.Should().BeFalse("la pantalla se queda antes de confirmar");
            var pid = await pausa.Alcanzada.Task;
            desdeElServidor = servicio.ProcesarAsync(CancellationToken.None);
            (await EsperaAlBloqueanteAsync(pid)).Should().BeTrue("el servidor toma la misma decisión mientras la pantalla no ha confirmado");
        }
        finally
        {
            pausa.Soltar.TrySetResult();
            await ((Task)desdeLaPantalla).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (desdeElServidor is not null)
                await desdeElServidor.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        (await desdeLaPantalla).Valor.Should().Be(1);
        var decision = await DecisionAsync(alta.Valor);
        decision.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.SingleAsync()).Id.Should().Be(decision.EvidenciaId!.Value);
    }

    /// <summary>
    /// Renovado o retirado de verdad por el Tenant de la Empresa contratista, con el listado de la base. El día se cuenta desde el
    /// plazo de Deshacer, no desde que falta.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_servidor_cierra_la_decision_de_hace_un_dia_cuyo_original_se_renovo_o_se_retiro(bool renovado)
    {
        await DarCarteraAsync();
        var espera = RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal + PlazoDelServidor;
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await reloj.AvanzarAsync(-espera);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(espera);
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var original = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
            if (renovado)
            {
                var nuevo = Documento.DeTrabajador(_ana, original.TipoDocumentoId, _hoy, VigenciaDocumento.VenceEl(_hoy.AddYears(2)),
                    $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf");
                tec.Documentos.Add(nuevo);
                await tec.SaveChangesAsync();
                original.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            }
            else
                original.MarcarComoEliminado(_usuarioContratista);
            await tec.SaveChangesAsync();
        }
        await using (var directo = AbrirContexto())
            (await CrearRegistro(directo, directo, reloj: reloj).Handle(new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion),
                VeredictoId: alta.Valor), CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.OriginalRetirado);
        await using var aplicacion = AplicacionSinSesion(reloj);
        using var servicio = Servicio(aplicacion);

        await servicio.ProcesarAsync(CancellationToken.None);

        (await DecisionAsync(alta.Valor)).Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.AnyAsync()).Should().BeFalse("la decisión no pasa nunca al Documento nuevo");
    }

    [Fact]
    public async Task Sin_autorizacion_vigente_un_Administrador_cierra_a_mano_la_decision_de_otro_y_queda_a_su_nombre()
    {
        var espera = VeredictoInbound.VentanaDeshacer + CerrarVeredictoInboundCommand.Espera + TimeSpan.FromSeconds(1);
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await reloj.AvanzarAsync(-espera);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(espera);
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            (await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento)).Revocar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }
        await using var otro = Contexto(_lector.Id, _relevoLector, conAuditoria: true);
        CerrarVeredictoInboundCommandHandler Cerrar(string rol) => new(new AutorizacionInboundQuePermite(), otro, Alcance(),
            new InvalidadorAlcanceInerte(), new CurrentUserServiceFalso(_relevoLector, rol, tenantOrigenId: _lector.Id),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_relevoLector)), otro, new VeredictoInboundRepository(otro),
            CrearRegistro(otro, otro, reloj: reloj, usuario: Relevo()), new LectorDocumentosInboundEnBase(otro), otro, otro, reloj,
            NullLogger<CerrarVeredictoInboundCommandHandler>.Instance);

        async Task<VeredictosSinAplicarInboundDto> SinAplicarAsync(Guid tenant)
        {
            await using var lista = Contexto(tenant, _relevoLector);
            return await new ObtenerVeredictosSinAplicarInboundQueryHandler(new AutorizacionInboundQuePermite(), lista, Alcance(),
                new CurrentUserServiceFalso(_relevoLector, Roles.GestorCae, tenantOrigenId: tenant),
                new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_relevoLector)), lista, lista, lista,
                new DirectorioSinNombres(), reloj)
                .Handle(new(), CancellationToken.None);
        }

        var pendientes = await SinAplicarAsync(_lector.Id);
        pendientes.Total.Should().Be(1);
        pendientes.Veredictos.Should().ContainSingle().Which.Should().Match<VeredictoSinAplicarInboundDto>(
            v => v.Id == alta.Valor && !string.IsNullOrEmpty(v.Centro) && v.TipoDocumento.Length > 0);
        (await SinAplicarAsync(_contratista.Id)).Veredictos.Should().BeEmpty("el Tenant de la Empresa contratista no ve decisiones ajenas");
        await using (var datos = Contexto(_lector.Id))
        {
            (await datos.Centros.SingleAsync(c => c.Id == _contrato.CentroId)).MarcarComoEliminado(_usuarioLector);
            await datos.SaveChangesAsync();
        }
        (await SinAplicarAsync(_lector.Id)).Veredictos.Should().ContainSingle().Which.Centro.Should().BeNull("eliminado el Centro, la decisión se puede cerrar igual");

        (await Cerrar(Roles.GestorCae).Handle(new(alta.Valor), CancellationToken.None)).Error
            .Should().Be(VeredictoInboundErrores.CierraQuienValidoOAdministrador);
        (await DecisionAsync(alta.Valor)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        (await Cerrar(Roles.Administrador).Handle(new(alta.Valor), CancellationToken.None)).Valor
            .Should().Be(CierreVeredictoInbound.CerradoSinAutorizacion);

        (await SinAplicarAsync(_lector.Id)).Total.Should().Be(0);
        (await DecisionAsync(alta.Valor)).Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.AnyAsync()).Should().BeFalse();
        var fila = await lectura.RegistrosAuditoria.SingleAsync(r => r.EntidadId == alta.Valor && r.Accion == RegistroAuditoria.AccionDecisionCerradaSinLectura);
        fila.ActorRealUsuarioId.Should().Be(_relevoLector);
    }

    private async Task<VeredictoInbound> DecisionAsync(Guid id)
    {
        await using var contexto = Contexto(_lector.Id);
        return await contexto.VeredictosInbound.SingleAsync(v => v.Id == id);
    }

    private async Task DarCarteraAsync()
    {
        await using var datos = Contexto(_lector.Id);
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Raiz(_lector.Id, ServicioCae.Outbound, ahora, ahora);
        datos.AsignacionesOperacion.Add(operacion);
        datos.AsignacionesCartera.Add(AsignacionCartera.Interna(operacion, _usuarioLector, AmbitoAsignacion.Universal, ahora, null, ahora));
        await datos.SaveChangesAsync();
    }

    private static AplicacionDecisionesInboundHostedService Servicio(ServiceProvider aplicacion) =>
        new(aplicacion.GetRequiredService<IServiceScopeFactory>(), eleccionLider: null!, aplicacion.GetRequiredService<TimeProvider>(),
            NullLogger<AplicacionDecisionesInboundHostedService>.Instance, aplicacion.GetRequiredService<IConfiguration>());

    private ServiceProvider AplicacionSinSesion(TimeProvider reloj)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = _cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = _rutaArchivos,
            [AplicacionDecisionesEnServidor.Clave] = "true",
            [DisponibilidadColaInicioInbound.Clave] = "true",
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        // El de la prueba: la decisión, el servicio, el comando y el disparador miran la misma hora.
        builder.Services.AddSingleton(reloj);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddLocalization();
        builder.Services.AddSingleton<IDataProtectionProvider>(_proteccion);
        // Como Program.cs.
        builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
        builder.Services.AddScoped<IActorAuditoria, ActorAuditoriaDesdeSesion>();
        builder.Services.AddScoped<IClienteActivoSeleccionado, ClienteActivoSeleccionado>();
        builder.Services.AddSingleton<RegistroSeleccionVigente>();
        builder.Services.AddScoped<IGuardaSeleccionVigente, GuardaSeleccionVigente>();
        builder.Services.AddScoped<ITenantActual, TenantActual>();
        builder.Services.AddScoped<AuthenticationStateProvider, SinCircuitoAbierto>();
        return builder.Services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>Los nombres de las cuentas no son de esta prueba.</summary>
    private sealed class DirectorioSinNombres() : DirectorioUsuariosTenant(null!, null!, null!, null!, null!, null!)
    {
        public override Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(
            IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
    }

    /// <summary>Fuera de un circuito, el proveedor de Blazor lanza.</summary>
    private sealed class SinCircuitoAbierto : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => throw new InvalidOperationException();
    }
}
