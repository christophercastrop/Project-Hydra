using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Commands.CrearTenantPropietario;
using CaeManager.Application.Tenants.Commands.MarcarParticipanteTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Plataforma;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Tenants;

// El mismo arnés y las mismas identidades que el alta de un Operador CAE externo.
public partial class CrearOperadorCaeExternoBajoRuntimeTests
{
    private readonly SeleccionParaRegistro _seleccion = new();

    private static CrearTenantPropietarioCommand AltaPropietario(string correo = EmailAdministrador) =>
        new("  Frío Sur  ", "  Frío Sur SL  ", " b-1234567-4 ", correo, "Marta Ruiz");

    private async Task<Result<TenantPropietarioCreado>> CrearPropietarioAsync(
        CrearTenantPropietarioCommand alta, ApplicationUser? actor = null)
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var handler = CrearHandler(ambito.ServiceProvider, actor ?? _actorPlataforma);
        using (AmbitoTenantExplicito.Establecer(_plataforma))
        {
            var resultado = await handler.Handle(alta, CancellationToken.None);
            AmbitoTenantExplicito.TenantIdActual.Should().Be(_plataforma);
            return resultado;
        }
    }

    [Fact]
    public async Task El_Tenant_propietario_nace_aislado_con_su_Empresa_y_cuenta_activable_sin_producto_ni_participacion()
    {
        var resultado = await CrearPropietarioAsync(AltaPropietario());
        resultado.EsExitoso.Should().BeTrue();
        var creado = resultado.Valor;
        creado.ToString().Should().NotContain(creado.TokenActivacion);
        var id = creado.TenantId;
        await using var control = ContextoPropietarioDeLaBase();
        var tenant = await control.Tenants.SingleAsync(t => t.Id == id);
        tenant.Nombre.Should().Be("Frío Sur");
        tenant.PerfilVocabulario.Should().Be(PerfilVocabularioTenant.ClienteDirecto);
        tenant.PuedeActuarComoOperadorCaeExterno.Should().BeFalse();
        tenant.EsParticipanteTec.Should().BeFalse();
        tenant.EstadoComercial.Should().Be(EstadoComercialTenant.SinSuscripcion);
        (await control.ParametrosSistema.IgnoreQueryFilters().CountAsync(p => p.TenantId == id)).Should().Be(1);
        await CatalogoInicialComprobado.ComprobarAsync(control, id);
        var raiz = await control.AsignacionesOperacion.IgnoreQueryFilters().SingleAsync(o => o.PropietarioTenantId == id);
        raiz.EsRaiz.Should().BeTrue();
        raiz.OperadorTenantId.Should().Be(id);
        (await control.ProductosContratados.IgnoreQueryFilters().AnyAsync(p => p.TenantId == id)).Should().BeFalse();
        (await control.CifsPropietarioTenant.AnyAsync(c => c.TenantId == id)).Should().BeFalse();
        await SinVinculoAsync(control, id);

        using var ambito = _arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        using (AmbitoTenantExplicito.Establecer(_plataforma))
            (await db.Empresas.IgnoreQueryFilters().AnyAsync(e => e.TenantId == id)).Should().BeFalse();

        _sesion.UsuarioId = null;
        _sesion.TenantOrigenId = null;
        using (AmbitoTenantExplicito.Establecer(id))
        {
            var empresa = await db.Empresas.AsNoTracking().SingleAsync();
            empresa.TenantId.Should().Be(id);
            empresa.EsPropia.Should().BeTrue();
            empresa.RazonSocial.Should().Be("Frío Sur SL");
            empresa.Cif.Should().Be("B12345674");
            var cuentas = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var cuenta = await cuentas.Users.SingleAsync(u => u.Id == creado.PrimerAdministradorUsuarioId);
            cuenta.TenantId.Should().Be(id);
            cuenta.PasswordHash.Should().BeNull();
            cuenta.Email.Should().Be(EmailAdministrador);
            (await cuentas.GetRolesAsync(cuenta)).Should().Equal([Roles.Administrador]);
            var token = System.Text.Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(creado.TokenActivacion));
            (await cuentas.VerifyUserTokenAsync(cuenta, cuentas.Options.Tokens.PasswordResetTokenProvider,
                UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token)).Should().BeTrue();
        }
    }

    [Fact]
    public async Task El_CIF_local_repetido_no_revela_la_otra_organizacion_ni_vincula_sus_datos()
    {
        var primera = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        var segunda = await CrearPropietarioAsync(AltaPropietario("otra@ejemplo.test") with
        {
            NombreOrganizacion = "Segunda",
            RazonSocial = "Segunda SL",
        });

        segunda.EsExitoso.Should().BeTrue();
        segunda.Valor.TenantId.Should().NotBe(primera.TenantId);
        await using var control = ContextoPropietarioDeLaBase();
        (await control.Empresas.IgnoreQueryFilters().CountAsync(e => e.Cif == "B12345674"
            && (e.TenantId == primera.TenantId || e.TenantId == segunda.Valor.TenantId))).Should().Be(2);
        await SinVinculoAsync(control, primera.TenantId);
        await SinVinculoAsync(control, segunda.Valor.TenantId);
        using var ambito = _arnes.Servicios.CreateScope();
        using var activo = AmbitoTenantExplicito.Establecer(segunda.Valor.TenantId);
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await db.Empresas.IgnoreQueryFilters().Where(e => e.Cif == "B12345674").Select(e => e.RazonSocial).ToListAsync())
            .Should().Equal("Segunda SL");
    }

    private static async Task SinVinculoAsync(CaeManagerDbContext control, Guid id)
    {
        (await control.DelegacionesTenant.IgnoreQueryFilters().AnyAsync(d => d.TenantClienteId == id || d.TenantConsultoraId == id))
            .Should().BeFalse();
        (await control.ConsentimientosLecturaDocumental.IgnoreQueryFilters().AnyAsync(c => c.TenantId == id)).Should().BeFalse();
        (await control.ContratosAcceso.IgnoreQueryFilters().AnyAsync(c => c.TenantContratistaId == id || c.TenantId == id))
            .Should().BeFalse();
        (await control.ParticipacionesContratoAcceso.IgnoreQueryFilters().AnyAsync(p => p.TenantContratistaId == id))
            .Should().BeFalse();
        (await control.ConsultasCifInbound.IgnoreQueryFilters().AnyAsync(c => c.TenantId == id)).Should().BeFalse();
    }

    [Fact]
    public async Task El_registro_posterior_admite_el_mismo_CIF_y_rechaza_la_segunda_declaracion_sin_marcar_el_Tenant()
    {
        var primera = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        (await RegistrarAsync(primera.TenantId)).EsExitoso.Should().BeTrue();
        var segunda = await CrearPropietarioAsync(AltaPropietario("segunda@ejemplo.test") with
        {
            NombreOrganizacion = "Segunda",
            RazonSocial = "Segunda SL",
        });
        segunda.EsExitoso.Should().BeTrue("el alta no consulta las declaraciones de otros Tenants");
        var id = segunda.Valor.TenantId;
        var registro = await RegistrarAsync(id);
        registro.Error.Codigo.Should().Be("ParticipanteTec.CifYaDeclarado");

        await using var control = ContextoPropietarioDeLaBase();
        (await control.CifsPropietarioTenant.SingleAsync(c => c.Cif == "B12345674")).TenantId.Should().Be(primera.TenantId);
        (await control.Tenants.SingleAsync(t => t.Id == primera.TenantId)).EsParticipanteTec.Should().BeTrue();
        (await control.Tenants.SingleAsync(t => t.Id == id)).EsParticipanteTec.Should().BeFalse();
        await SinVinculoAsync(control, id);
    }

    private async Task<Result> RegistrarAsync(Guid id)
    {
        var ahora = DateTime.UtcNow;
        var concesion = ConcesionPrivilegio.SobreTenants(_actorPlataforma.Id, CapacidadPrivilegio.Aprovisionamiento,
            [id], ahora.AddMinutes(-5), ahora.AddHours(2));
        var sesion = SesionPrivilegiada.Abrir(concesion, id, "Registro del CIF de la empresa", ahora,
            ventana: TimeSpan.FromHours(1), usuarioSimuladoId: null, ticket: null);
        await using (var control = ContextoPropietarioDeLaBase())
        {
            control.ConcesionesPrivilegio.Add(concesion);
            control.SesionesPrivilegiadas.Add(sesion);
            await control.SaveChangesAsync();
        }

        _actorAuditoria.Sesion = sesion.Id;
        _seleccion.TenantIdSeleccionado = id;
        _seleccion.SesionPrivilegiadaIdSeleccionada = sesion.Id;
        try
        {
            using var activo = AmbitoTenantExplicito.Establecer(id);
            using var ambito = _arnes.Servicios.CreateScope();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var actual = ambito.ServiceProvider.GetRequiredService<ITenantActual>();
            var privilegiada = new SesionPrivilegiadaActual(db, _seleccion, _sesion);
            var elevar = new ElevacionEscrituraAprovisionamientoBehavior<MarcarTenantComoParticipanteTecCommand, Result>(
                privilegiada, actual, new ElevacionEscrituraPrivilegiada(db));
            var handler = new MarcarTenantComoParticipanteTecCommandHandler(actual, privilegiada,
                new TenantRepository(db), new CifPropietarioTenantRepository(db), new TransaccionDeComando(db));
            var comando = new MarcarTenantComoParticipanteTecCommand(AltaPropietario().Cif);
            return await elevar.Handle(comando, ct => handler.Handle(comando, ct), CancellationToken.None);
        }
        finally
        {
            _actorAuditoria.Sesion = null;
            _seleccion.TenantIdSeleccionado = null;
            _seleccion.SesionPrivilegiadaIdSeleccionada = null;
        }
    }

    private sealed class SeleccionParaRegistro : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado { get; set; }
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada { get; set; }
    }

    [Fact]
    public async Task Ni_el_rol_Administrador_ni_una_concesion_acotada_permiten_sondear_nombres()
    {
        var antes = await ContarAsync();
        await using var control = ContextoPropietarioDeLaBase();
        var existente = (await control.Tenants.SingleAsync(t => t.Id == _tenantBeneficiario)).Nombre;
        var alta = AltaPropietario() with { NombreOrganizacion = $" {existente} " };
        (await CrearPropietarioAsync(alta, _administradorSinConcesion)).Error.Codigo.Should().Be("TenantPropietario.SinPermiso");

        var ahora = DateTime.UtcNow;
        control.ConcesionesPrivilegio.Add(ConcesionPrivilegio.SobreTenants(
            _administradorSinConcesion.Id, CapacidadPrivilegio.AdminPlataforma, [_tenantBeneficiario],
            ahora.AddMinutes(-5), ahora.AddHours(2)));
        await control.SaveChangesAsync();
        (await CrearPropietarioAsync(alta, _administradorSinConcesion)).Error.Codigo.Should().Be("TenantPropietario.SinPermiso");
        (await CrearPropietarioAsync(alta)).Error.Codigo.Should().Be("TenantPropietario.NombreDuplicado");
        (await ContarAsync()).Should().Be(antes);
    }

    [Fact]
    public async Task El_Actor_de_Plataforma_sabe_que_el_correo_esta_en_uso_sin_saber_en_que_Tenant_y_el_alta_se_revierte()
    {
        var ajena = await SembrarUsuarioAsync("otra", _tenantBeneficiario, Roles.GestorCae);
        var antes = await ContarAsync();
        var resultado = await CrearPropietarioAsync(AltaPropietario(ajena.Email!));
        resultado.Error.Should().Be(ErroresCrearTenantPropietario.PrimerAdministradorNoCreado);
        resultado.Error.Mensaje.Should().Contain("Revisa el correo").And.NotContain(_tenantBeneficiario.ToString());
        (await ContarAsync()).Should().Be(antes);
        (await CrearPropietarioAsync(AltaPropietario())).EsExitoso.Should().BeTrue();
    }
}
