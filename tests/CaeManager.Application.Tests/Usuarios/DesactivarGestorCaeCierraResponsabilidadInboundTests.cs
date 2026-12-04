using CaeManager.Application.Operaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Operaciones;
using CaeManager.Application.Tests.Operaciones.IncorporacionCartera;
using CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario;
using CaeManager.Domain.Operaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Usuarios;

public partial class GestionCuentasCommandsTests
{
    /// <summary>
    /// Q25, PR-6: desactivar a un Gestor CAE cierra también sus Asignaciones de Cartera Inbound (la responsabilidad
    /// Inbound), sin traspasarlas, y avisa de los Tenants TCE que se quedan sin ningún Gestor CAE responsable. Anidada en
    /// <see cref="GestionCuentasCommandsTests"/> para reutilizar su arnés de desactivación. Que la consulta real filtre
    /// servicio y Operador CAE bajo RLS lo prueba <c>ResponsabilidadInboundBajoRuntimeTests</c> en integración.
    /// </summary>
    public class DesactivarGestorCaeCierraResponsabilidadInboundTests
    {
        private static readonly Guid TenantTce1 = Guid.NewGuid();
        private static readonly Guid TenantTce2 = Guid.NewGuid();

        private static IEnumerable<ResponsabilidadInboundFalsa.Cartera> Vivas(ResponsabilidadInboundFalsa inbound, Guid usuario) =>
            inbound.Carteras.Where(c => c.UsuarioId == usuario && c.Cierre is null);

        /// <summary>Gestor CAE sin ninguna cartera Outbound: solo la responsabilidad Inbound que le dé el test.</summary>
        private static (CambiarActivacionUsuarioCommandHandler Handler, AvisoSinGestorCaeAnotado Aviso, TransaccionDeComandoFalsa Transaccion)
            SinCarteraOutbound(ResponsabilidadInboundFalsa inbound)
        {
            var roles = new DirectorioRolesEnOrigen();
            roles.Asignar(Actor, Tenant, "Administrador");
            var aviso = new AvisoSinGestorCaeAnotado();
            var transaccion = new TransaccionDeComandoFalsa();
            var handler = new CambiarActivacionUsuarioCommandHandler(
                new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") }, ActorCon("Administrador"), EnSuTenant, transaccion,
                new BloqueoCarteraUsuarioFalso(), new CatalogoIncorporacionCarteraFalso(), new DirectorioDestinosCarteraFalso(null), roles,
                HayOtroAdministrador, aviso, CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), inbound);
            return (handler, aviso, transaccion);
        }

        [Fact]
        public async Task Con_destino_la_cartera_Outbound_pasa_como_antes_y_la_Inbound_se_cierra_sin_traspasarse()
        {
            var otroOperador = Guid.NewGuid();
            var inbound = new ResponsabilidadInboundFalsa()
                .ConOperacion(Tenant, TenantTce1, "TCE Uno").ConOperacion(Tenant, TenantTce2, "TCE Dos")
                .ConCartera(Tenant, TenantTce1, Cuenta).ConCartera(Tenant, TenantTce2, Cuenta)
                .ConCartera(Tenant, TenantTce1, Destino)
                .ConCartera(otroOperador, TenantTce2, Cuenta);
            var e = DesactivacionDeGestorConCartera(inbound: inbound);

            var resultado = await e.Handler.Handle(new(Cuenta, false, Destino), default);

            resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);
            // Outbound, exactamente como antes (regresión de Desactivar_a_un_Gestor_CAE_con_destino_pasa_cada_cartera...).
            e.Catalogo.Retiradas.Select(r => r.PropietarioTenantId).Should().BeEquivalentTo([Beneficiario1, Beneficiario2]);
            e.Catalogo.IncorporacionesDirectas.Select(i => i.Item1).Should().BeEquivalentTo([Beneficiario1, Beneficiario2]);
            // Inbound: las del desactivado bajo su Operador CAE se cierran con RetiradaPorElOperador; ninguna pasa al destino.
            inbound.Carteras.Where(c => c.UsuarioId == Cuenta && c.OperadorTenantId == Tenant)
                .Should().HaveCount(2).And.OnlyContain(c => c.Cierre == MotivoCierreAsignacion.RetiradaPorElOperador);
            Vivas(inbound, Destino).Should().ContainSingle("la del destino sobre TCE Uno ya existía y no se toca; no recibe TCE Dos");
            Vivas(inbound, Cuenta).Should().ContainSingle(c => c.OperadorTenantId == otroOperador,
                "la cartera bajo otro Operador CAE no es de este Operador CAE y no se ve desde su Tenant de origen");
            inbound.TenantsAlEscribir.Should().BeEquivalentTo(new Guid?[] { TenantTce1, TenantTce2 }, "cada cierre con el Tenant TCE como ámbito");
            inbound.TenantsAlGuardar.Should().BeEquivalentTo(new Guid?[] { TenantTce1, TenantTce2 });
            var aviso = e.Aviso.Avisos.Should().ContainSingle().Subject;
            aviso.SinGestorCae.Select(t => t.PropietarioTenantId).Should().Equal(
                [TenantTce2], "TCE Uno sigue con el destino como responsable; TCE Dos se queda sin ninguno");
            e.Transaccion.Confirmadas.Should().Be(1);
        }

        [Fact]
        public async Task Sin_cartera_Outbound_no_exige_decision_cierra_la_Inbound_y_avisa_del_Tenant_TCE_sin_responsable()
        {
            var inbound = new ResponsabilidadInboundFalsa().ConOperacion(Tenant, TenantTce1, "TCE Uno").ConCartera(Tenant, TenantTce1, Cuenta);
            var (handler, aviso, transaccion) = SinCarteraOutbound(inbound);

            var resultado = await handler.Handle(new(Cuenta, false), default);

            resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);
            Vivas(inbound, Cuenta).Should().BeEmpty();
            var unico = aviso.Avisos.Should().ContainSingle().Subject;
            unico.OperadorTenantId.Should().Be(Tenant);
            unico.SinGestorCae.Should().Equal([new TenantEnCarteraDeGestor(TenantTce1, "TCE Uno")]);
            transaccion.Confirmadas.Should().Be(1);
        }

        [Fact]
        public async Task No_avisa_si_al_Tenant_TCE_le_queda_otro_Gestor_CAE_responsable()
        {
            var otroGestor = Guid.NewGuid();
            var inbound = new ResponsabilidadInboundFalsa().ConOperacion(Tenant, TenantTce1)
                .ConCartera(Tenant, TenantTce1, Cuenta).ConCartera(Tenant, TenantTce1, otroGestor);
            var (handler, aviso, _) = SinCarteraOutbound(inbound);

            (await handler.Handle(new(Cuenta, false), default)).EsExitoso.Should().BeTrue();

            Vivas(inbound, Cuenta).Should().BeEmpty();
            Vivas(inbound, otroGestor).Should().ContainSingle();
            aviso.Avisos.Should().BeEmpty();
        }

        [Fact]
        public async Task Una_carrera_perdida_al_cerrar_la_Inbound_deshace_toda_la_desactivacion()
        {
            var inbound = new ResponsabilidadInboundFalsa { PierdeLaCarrera = true }
                .ConOperacion(Tenant, TenantTce1).ConCartera(Tenant, TenantTce1, Cuenta);
            var (handler, aviso, transaccion) = SinCarteraOutbound(inbound);

            var resultado = await handler.Handle(new(Cuenta, false), default);

            resultado.Error.Codigo.Should().Be(CambiarActivacionUsuarioCommandHandler.PrincipalNoRelevado.Codigo);
            transaccion.Confirmadas.Should().Be(0);
            transaccion.Deshechas.Should().Be(1);
            aviso.Avisos.Should().BeEmpty();
        }
    }
}
