using System.Text;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Commands.CrearOperadorCaeExterno;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.GenerarActivacionUsuario;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Plataforma;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Tenants;

public partial class CrearOperadorCaeExternoBajoRuntimeTests
{
    [Theory]
    [InlineData(false, true, "AltaTenant.SinDobleFactor")]
    [InlineData(true, false, "AltaTenant.TotpNoVerificado")]
    public async Task Ambas_altas_y_la_reemision_exigen_segundo_factor_activo_y_reciente(
        bool activo, bool reciente, string codigo)
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        var antes = await ContarAsync();
        _sesion.DobleFactorActivo = activo;
        _sesion.TotpReciente = () => reciente;

        var propietario = await CrearPropietarioAsync(AltaPropietario("otra@ejemplo.test") with { NombreOrganizacion = "Otra" });
        var externo = await EjecutarAsync(_actorPlataforma, "externo@ejemplo.test");
        propietario.Error.Codigo.Should().Be(codigo);
        externo.Error.Codigo.Should().Be(codigo);
        (await RenovarInicialAsync()).Error.Codigo.Should().Be(codigo);
        (await RenovarInicialAsync(nombre: "Inexistente")).Error.Codigo.Should().Be(codigo);
        (await ContarAsync()).Should().Be(antes);
        await ComprobarSinReemisionAsync(alta.PrimerAdministradorUsuarioId);
    }

    // El primer TOTP sigue siendo reciente, pero se desactiva el factor antes de emitir.
    private bool DesactivarFactorTrasVerificarTotp()
    {
        _sesion.DobleFactorActivo = false;
        return true;
    }

    [Fact]
    public async Task Si_se_desactiva_el_segundo_factor_durante_el_alta_del_Operador_CAE_externo_se_revierte_el_alta()
    {
        var antes = await ContarAsync();
        _sesion.TotpReciente = DesactivarFactorTrasVerificarTotp;

        var resultado = await EjecutarAsync(_actorPlataforma, EmailAdministrador);

        resultado.Error.Codigo.Should().Be("AltaTenant.SinDobleFactor");
        (await ContarAsync()).Should().Be(antes);
    }

    [Fact]
    public async Task Si_se_desactiva_el_segundo_factor_durante_la_reemision_se_conserva_el_rechazo_generico()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        _sesion.TotpReciente = DesactivarFactorTrasVerificarTotp;

        (await RenovarInicialAsync()).Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        await ComprobarSinReemisionAsync(alta.PrimerAdministradorUsuarioId);
    }

    [Fact]
    public async Task Si_el_codigo_deja_de_ser_reciente_antes_de_emitir_el_enlace_se_revierte_el_alta()
    {
        var antes = await ContarAsync();
        var comprobaciones = 0;
        _sesion.TotpReciente = () => ++comprobaciones == 1;

        var resultado = await CrearPropietarioAsync(AltaPropietario());

        resultado.Error.Codigo.Should().Be("AltaTenant.TotpNoVerificado");
        (await ContarAsync()).Should().Be(antes);
    }

    [Fact]
    public async Task Si_el_codigo_deja_de_ser_reciente_mientras_se_espera_el_candado_no_se_reemite()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        var comprobaciones = 0;
        _sesion.TotpReciente = () => ++comprobaciones == 1;

        (await RenovarInicialAsync()).Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        comprobaciones.Should().Be(2);
        await ComprobarSinReemisionAsync(alta.PrimerAdministradorUsuarioId);
    }

    [Fact]
    public async Task Reemitir_invalida_el_enlace_del_alta_audita_al_actor_real_y_se_cierra_tras_activar()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        var cuentaId = alta.PrimerAdministradorUsuarioId;
        var nuevo = await RenovarInicialAsync();
        nuevo.EsExitoso.Should().BeTrue();
        nuevo.Valor.UsuarioInicialId.Should().Be(cuentaId);
        nuevo.Valor.ToString().Should().NotContain(nuevo.Valor.TokenCodificado);

        _sesion.UsuarioId = null;
        _sesion.TenantOrigenId = null;
        _actorAuditoria.Actual = null;
        using (AmbitoTenantExplicito.Establecer(alta.TenantId))
        {
            using var ambito = _arnes.Servicios.CreateScope();
            var cuentas = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var cuenta = await cuentas.Users.SingleAsync(u => u.Id == cuentaId);
            var anterior = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(alta.TokenActivacion));
            (await cuentas.VerifyUserTokenAsync(cuenta, cuentas.Options.Tokens.PasswordResetTokenProvider,
                UserManager<ApplicationUser>.ResetPasswordTokenPurpose, anterior)).Should().BeFalse();
            var token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(nuevo.Valor.TokenCodificado));
            (await cuentas.ResetPasswordAsync(cuenta, token, "Arnes#2026Seguro")).Succeeded.Should().BeTrue();
            var segundoUso = await cuentas.ResetPasswordAsync(cuenta, token, "Otro#2026Seguro");
            segundoUso.Succeeded.Should().BeFalse();
            segundoUso.Errors.Should().Contain(e => e.Code == nameof(IdentityErrorDescriber.InvalidToken));
        }

        (await RenovarInicialAsync()).EsFallido.Should().BeTrue();
        await using var control = ContextoPropietarioDeLaBase();
        var emisiones = await control.RegistrosAuditoria.IgnoreQueryFilters()
            .Where(r => r.EntidadTipo == EntidadTipoAuditoria.Usuario && r.EntidadId == cuentaId
                        && r.Accion == RegistroAuditoria.AccionActivacionEmitida)
            .ToListAsync();
        emisiones.Should().HaveCount(2, "solo se emitieron el enlace del alta y su sustituto");
        foreach (var fila in emisiones)
        {
            fila.TenantId.Should().Be(alta.TenantId);
            fila.ActorRealUsuarioId.Should().Be(_actorPlataforma.Id);
            fila.UsuarioId.Should().Be(_actorPlataforma.Id);
            fila.ViaAcceso.Should().Be(TipoViaAccesoAuditoria.Normal);
            $"{fila.DatosAntes}{fila.DatosDespues}".Should().NotContain(nuevo.Valor.TokenCodificado);
        }
    }

    [Fact]
    public async Task El_enlace_reemitido_caduca_con_el_plazo_de_Identity()
    {
        var servicios = new ServiceCollection();
        servicios.AddInfrastructure(new ConfigurationBuilder().Build(), new EntornoDePrueba("Testing"));
        using var proveedor = servicios.BuildServiceProvider();
        var plazo = proveedor.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value.TokenLifespan;
        plazo.Should().Be(TimeSpan.FromMinutes(60));

        // El proveedor de Identity mide el tiempo de pared. En el turno largo se observa
        // el plazo íntegro. El recorrido breve solo acorta la vida en este arnés aislado.
        var completo = Environment.GetEnvironmentVariable("TALVEG_PRUEBA_ACTIVACION_60_MIN") == "1";
        var opciones = _arnes.Servicios.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value;
        opciones.TokenLifespan = completo ? plazo : TimeSpan.FromSeconds(5);
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        var emitida = (await RenovarInicialAsync()).Valor;
        _sesion.UsuarioId = null;
        _sesion.TenantOrigenId = null;
        _actorAuditoria.Actual = null;
        using var destino = AmbitoTenantExplicito.Establecer(alta.TenantId);
        using var ambito = _arnes.Servicios.CreateScope();
        var cuentas = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var cuenta = await cuentas.Users.SingleAsync(u => u.Id == alta.PrimerAdministradorUsuarioId);
        var token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(emitida.TokenCodificado));
        if (completo)
            await Task.Delay(plazo - TimeSpan.FromMinutes(1));
        (await cuentas.VerifyUserTokenAsync(cuenta, cuentas.Options.Tokens.PasswordResetTokenProvider,
            UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token)).Should().BeTrue();
        await Task.Delay(completo ? TimeSpan.FromMinutes(2) : opciones.TokenLifespan + TimeSpan.FromSeconds(1));
        var consumo = await cuentas.ResetPasswordAsync(cuenta, token, "Arnes#2026Seguro");
        consumo.Succeeded.Should().BeFalse();
        consumo.Errors.Should().Contain(e => e.Code == nameof(IdentityErrorDescriber.InvalidToken));
    }

    [Theory]
    [InlineData("sin historial")]
    [InlineData("altas simultáneas")]
    [InlineData("acceso externo")]
    [InlineData("destino suspendido")]
    public async Task Plataforma_exige_la_cuenta_inicial_inequivoca_y_pendiente_en_una_organizacion_activa(string caso)
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        var id = alta.PrimerAdministradorUsuarioId;
        await using var control = ContextoPropietarioDeLaBase();
        var sello = (await control.Users.AsNoTracking().SingleAsync(u => u.Id == id)).SecurityStamp;
        switch (caso)
        {
            case "sin historial":
                _sinHistorialDeAlta = true;
                break;
            case "altas simultáneas":
                var primera = await control.RegistrosAuditoria.IgnoreQueryFilters().SingleAsync(r =>
                    r.EntidadId == id && r.EntidadTipo == EntidadTipoAuditoria.Usuario && r.Accion == "Creado");
                var otra = new RegistroAuditoria(EntidadTipoAuditoria.Usuario, Guid.NewGuid(), "Creado", null, null,
                    _actorPlataforma.Id, TipoActorAuditoria.Persona, _actorPlataforma.Id, TipoViaAccesoAuditoria.Normal);
                var fila = control.RegistrosAuditoria.Add(otra);
                fila.Property(r => r.TenantId).CurrentValue = alta.TenantId;
                fila.Property(r => r.FechaUtc).CurrentValue = primera.FechaUtc;
                break;
            case "acceso externo":
                control.UserLogins.Add(new IdentityUserLogin<Guid>
                {
                    UserId = id,
                    LoginProvider = "Prueba",
                    ProviderKey = Guid.NewGuid().ToString(),
                });
                break;
            case "destino suspendido":
                (await control.Tenants.SingleAsync(t => t.Id == alta.TenantId)).Suspender();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(caso));
        }
        await control.SaveChangesAsync();
        var rechazo = await RenovarInicialAsync();
        rechazo.EsFallido.Should().BeTrue();
        rechazo.Error.Should().Be((await RenovarInicialAsync(nombre: "No existe")).Error);
        (await control.Users.AsNoTracking().SingleAsync(u => u.Id == id)).SecurityStamp.Should().Be(sello);
        await ComprobarSinReemisionAsync(id);
    }

    private bool _sinHistorialDeAlta;
    private Func<Task>? _trasLeerCuenta;
    private bool _guardadoDuranteReemision;

    private sealed class HistorialSinAltas(IAuditoriaQueryContext origen) : IAuditoriaQueryContext
    {
        public IQueryable<RegistroAuditoria> RegistrosAuditoria => origen.RegistrosAuditoria.Where(r => r.Accion != "Creado");
        public IQueryable<RegistroAccesoDocumentoSensible> RegistrosAccesoDocumentoSensible => origen.RegistrosAccesoDocumentoSensible;
    }

    [Fact]
    public async Task Si_cambia_la_version_entre_lecturas_se_revierte_el_enlace_ya_guardado()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        var id = alta.PrimerAdministradorUsuarioId;
        await using var control = ContextoPropietarioDeLaBase();
        var cuenta = await control.Users.SingleAsync(u => u.Id == id);
        var sello = cuenta.SecurityStamp;
        var versionConcurrente = Guid.NewGuid().ToString();
        _trasLeerCuenta = async () =>
        {
            cuenta.ConcurrencyStamp = versionConcurrente;
            await control.SaveChangesAsync();
        };

        (await RenovarInicialAsync()).EsFallido.Should().BeTrue();
        _guardadoDuranteReemision.Should().BeTrue("la segunda lectura ya permitió guardar antes de comparar versiones");
        var actual = await control.Users.AsNoTracking().SingleAsync(u => u.Id == id);
        actual.ConcurrencyStamp.Should().Be(versionConcurrente);
        actual.SecurityStamp.Should().Be(sello);
        await ComprobarSinReemisionAsync(id);
    }

    private sealed class CuentasConCambioConcurrente(UserManager<ApplicationUser> usuarios, PuertaAccesoDatos puerta,
        DirectorioUsuariosTenant directorio, CaeManagerDbContext db, Func<Task> trasLeer)
        : GestionCuentasUsuarioIdentity(usuarios, puerta, directorio, db)
    {
        public override async Task<bool> EsPropiaDelTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default)
        {
            var propia = await base.EsPropiaDelTenantActualAsync(usuarioId, cancellationToken);
            await trasLeer();
            return propia;
        }
    }

    [Fact]
    public async Task Dos_reemisiones_simultaneas_esperan_el_mismo_candado_y_solo_vale_la_ultima()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        await using var control = ContextoPropietarioDeLaBase();
        await using var bloqueo = await control.Database.BeginTransactionAsync();
        await AdministradoresDelTenant.BloquearAsync(control, alta.TenantId, default);
        var conexion = (NpgsqlConnection)control.Database.GetDbConnection();
        var primera = RenovarInicialAsync();
        var segunda = RenovarInicialAsync();
        var esperanAmbas = false;
        try
        {
            await using var espera = new NpgsqlCommand("""
                SELECT count(*) FROM pg_locks ocupado JOIN pg_locks pendiente
                  USING (locktype, database, classid, objid, objsubid)
                WHERE ocupado.pid = pg_backend_pid() AND ocupado.locktype = 'advisory'
                  AND ocupado.granted AND NOT pendiente.granted
                """, conexion);
            for (var n = 0; n < 200 && !primera.IsCompleted && !segunda.IsCompleted; n++)
            {
                if (await espera.ExecuteScalarAsync() is 2L)
                {
                    esperanAmbas = true;
                    break;
                }
                await Task.Delay(25);
            }
        }
        finally
        {
            await bloqueo.RollbackAsync();
        }

        var respuestas = await Task.WhenAll(primera, segunda);
        esperanAmbas.Should().BeTrue();
        respuestas.Should().OnlyContain(r => r.EsExitoso);
        var una = respuestas[0].Valor;
        var otra = respuestas[1].Valor;
        var (anterior, ultima) = una.VersionNueva == otra.VersionAnterior ? (una, otra) : (otra, una);
        anterior.VersionNueva.Should().Be(ultima.VersionAnterior);
        _sesion.UsuarioId = null;
        _sesion.TenantOrigenId = null;
        _actorAuditoria.Actual = null;
        using var destino = AmbitoTenantExplicito.Establecer(alta.TenantId);
        using var ambito = _arnes.Servicios.CreateScope();
        var cuentas = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var cuenta = await cuentas.Users.SingleAsync(u => u.Id == alta.PrimerAdministradorUsuarioId);
        Task<bool> VerificarAsync(ActivacionEmitida enlace) => cuentas.VerifyUserTokenAsync(cuenta,
            cuentas.Options.Tokens.PasswordResetTokenProvider, UserManager<ApplicationUser>.ResetPasswordTokenPurpose,
            Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(enlace.TokenCodificado)));
        (await VerificarAsync(anterior)).Should().BeFalse();
        (await VerificarAsync(ultima)).Should().BeTrue();
        (await control.RegistrosAuditoria.IgnoreQueryFilters().CountAsync(r => r.EntidadId == cuenta.Id
            && r.Accion == RegistroAuditoria.AccionActivacionEmitida)).Should().Be(3);
    }

    [Fact]
    public async Task Una_cuenta_pendiente_desactivada_no_se_puede_recuperar_desde_Plataforma()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        await using var control = ContextoPropietarioDeLaBase();
        var cuenta = await control.Users.SingleAsync(u => u.Id == alta.PrimerAdministradorUsuarioId);
        cuenta.Desactivar();
        await control.SaveChangesAsync();
        (await RenovarInicialAsync()).EsFallido.Should().BeTrue();
        await ComprobarSinReemisionAsync(cuenta.Id);
    }

    [Fact]
    public async Task Una_segunda_cuenta_pendiente_no_sustituye_a_la_del_alta_aunque_quede_sola()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        const string correo = "segunda@ejemplo.test";
        var segunda = new ApplicationUser
        {
            UserName = correo,
            Email = correo,
            EmailConfirmed = true,
            NombreCompleto = "Segunda cuenta",
            TenantId = alta.TenantId,
        };
        using (AmbitoTenantExplicito.Establecer(alta.TenantId))
        {
            using var ambito = _arnes.Servicios.CreateScope();
            var cuentas = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            (await cuentas.CreateAsync(segunda)).Succeeded.Should().BeTrue();
            (await cuentas.AddToRoleAsync(segunda, Roles.Administrador)).Succeeded.Should().BeTrue();
        }

        await using var control = ContextoPropietarioDeLaBase();
        var primera = await control.Users.SingleAsync(u => u.Id == alta.PrimerAdministradorUsuarioId);
        primera.Desactivar();
        await control.SaveChangesAsync();

        (await RenovarInicialAsync(correo: correo)).EsFallido.Should().BeTrue();
        (await control.RegistrosAuditoria.IgnoreQueryFilters().AnyAsync(r => r.EntidadId == segunda.Id
            && r.Accion == RegistroAuditoria.AccionActivacionEmitida)).Should().BeFalse();
        await ComprobarSinReemisionAsync(primera.Id);
    }

    [Fact]
    public async Task Otro_Administrador_activo_impide_renovar_aunque_la_cuenta_inicial_siga_pendiente()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        await SembrarUsuarioAsync("segundo", alta.TenantId, Roles.Administrador);
        (await RenovarInicialAsync()).EsFallido.Should().BeTrue();
        await ComprobarSinReemisionAsync(alta.PrimerAdministradorUsuarioId);
    }

    private IAutorizacionAdminPlataforma? _autorizacionReemision;
    private ISesionPrivilegiadaActual? _sesionReemision;

    [Fact]
    public async Task Si_caduca_la_concesion_global_entre_comprobaciones_no_se_reemite_el_enlace()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        var autorizacion = new ConcesionGlobalQueCaduca();
        _autorizacionReemision = autorizacion;

        var resultado = await RenovarInicialAsync();

        autorizacion.Consultas.Should().Be(2);
        resultado.Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        await ComprobarSinReemisionAsync(alta.PrimerAdministradorUsuarioId);
    }

    [Fact]
    public async Task Una_Sesion_Privilegiada_detectada_solo_al_revalidar_impide_la_reemision()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        _sesionReemision = new SesionAlRevalidar();

        var resultado = await RenovarInicialAsync();

        resultado.Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);
        await ComprobarSinReemisionAsync(alta.PrimerAdministradorUsuarioId);
    }

    private sealed class ConcesionGlobalQueCaduca : IAutorizacionAdminPlataforma
    {
        public int Consultas { get; private set; }
        public Task<bool> PuedeGlobalmenteAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(++Consultas == 1);
        public Task<bool> PuedeSobreTenantAsync(Guid usuarioId, Guid tenantObjetivoId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class SesionAlRevalidar : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(new SesionPrivilegiadaActiva(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, null));
    }

    [Fact]
    public async Task Exige_concesion_global_origen_sesion_normal_y_coincidencia_de_organizacion_y_correo()
    {
        var alta = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        (await RenovarInicialAsync(actor: _administradorSinConcesion)).EsFallido.Should().BeTrue();
        await using var control = ContextoPropietarioDeLaBase();
        control.ConcesionesPrivilegio.Add(ConcesionPrivilegio.SobreTenants(
            _administradorSinConcesion.Id, CapacidadPrivilegio.AdminPlataforma, [alta.TenantId],
            DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddHours(1)));
        await control.SaveChangesAsync();
        (await RenovarInicialAsync(actor: _administradorSinConcesion)).EsFallido.Should().BeTrue();
        (await RenovarInicialAsync(seleccion: alta.TenantId)).EsFallido.Should().BeTrue();
        _actorAuditoria.Sesion = Guid.NewGuid();
        (await RenovarInicialAsync()).EsFallido.Should().BeTrue();
        _actorAuditoria.Sesion = null;
        var otra = await RenovarInicialAsync(nombre: "Otra organización");
        var correo = await RenovarInicialAsync(correo: "otra@ejemplo.test");
        otra.EsFallido.Should().BeTrue();
        correo.EsFallido.Should().BeTrue();
        correo.Error.Should().Be(otra.Error);
        (await RenovarInicialAsync(correo: EmailAdministrador.ToUpperInvariant())).Error.Should().Be(otra.Error);
        await ComprobarSinReemisionAsync(alta.PrimerAdministradorUsuarioId);
    }

    private async Task ComprobarSinReemisionAsync(Guid cuentaId)
    {
        await using var control = ContextoPropietarioDeLaBase();
        (await control.RegistrosAuditoria.IgnoreQueryFilters().CountAsync(r => r.EntidadId == cuentaId
            && r.Accion == RegistroAuditoria.AccionActivacionEmitida)).Should().Be(1);
    }

    private async Task<Result<ActivacionEmitida>> RenovarInicialAsync(
        ApplicationUser? actor = null, Guid? seleccion = null, string nombre = "Frío Sur", string correo = EmailAdministrador)
    {
        actor ??= _actorPlataforma;
        _actorAuditoria.Actual = _sesion.UsuarioId = actor.Id;
        _sesion.TenantOrigenId = actor.TenantId;
        using var origen = AmbitoTenantExplicito.Establecer(seleccion ?? _plataforma);
        using var ambito = _arnes.Servicios.CreateScope();
        var servicios = ambito.ServiceProvider;
        var db = servicios.GetRequiredService<CaeManagerDbContext>();
        var directorio = servicios.GetRequiredService<DirectorioUsuariosTenant>();
        var actual = servicios.GetRequiredService<ITenantActual>();
        var usuarios = servicios.GetRequiredService<UserManager<ApplicationUser>>();
        var puerta = servicios.GetRequiredService<PuertaAccesoDatos>();
        var cuentas = _trasLeerCuenta is { } cambio
            ? new CuentasConCambioConcurrente(usuarios, puerta, directorio, db, cambio)
            : new GestionCuentasUsuarioIdentity(usuarios, puerta, directorio, db);
        if (_trasLeerCuenta is not null)
            db.SavedChanges += (_, evento) => _guardadoDuranteReemision |= evento.EntitiesSavedCount > 0;
        var plataforma = new ReemisionInicialPorPlataforma(_sesion, _actorAuditoria, _sesionReemision ?? new SesionPrivilegiadaAusente(),
            _autorizacionReemision ?? new AutorizacionAdminPlataformaPorConcesion(db), actual, db, _sinHistorialDeAlta ? new HistorialSinAltas(db) : db,
            new TransaccionDeComando(db),
            new AdministradoresDelTenant(db, directorio), directorio, cuentas);
        var handler = new GenerarActivacionUsuarioCommandHandler(cuentas, _sesion, actual, plataforma: plataforma);
        var resultado = await handler.Handle(GenerarActivacionUsuarioCommand.DesdePlataforma(nombre, correo), default);
        actual.TenantId.Should().Be(seleccion ?? _plataforma);
        return resultado;
    }
}
