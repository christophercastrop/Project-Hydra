using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    /// <summary>
    /// Con <see cref="AlcanceDatosService"/> real: tras la baja del Centro termina lo abierto exactamente quien veía ese Centro
    /// antes de la baja. Una cartera u operación por Centro no concede nada hoy, tampoco sobre el suyo; si algún día lo
    /// concediera, la igualdad con el alcance anterior falla para el otro Centro y obliga a revisar el criterio.
    /// </summary>
    [Theory]
    [InlineData("Tenant entero", true)]
    [InlineData("operación de su Cliente empresarial", true)]
    [InlineData("operación de otro Cliente empresarial", false)]
    [InlineData("cartera de otro Centro del mismo Cliente", false)]
    [InlineData("operación de otro Centro del mismo Cliente", false)]
    [InlineData("cartera de ese mismo Centro", false)]
    [InlineData("sin cartera", false)]
    [InlineData("cartera retirada después de la baja", true)]
    public async Task Tras_la_baja_del_Centro_termina_lo_abierto_exactamente_quien_lo_veia_antes(string cartera, bool loVeia)
    {
        var hoy = DiaDeNegocio.Hoy();
        var gestor = Guid.NewGuid();
        Guid centroB, contrato, iniciada, futura, asignacion = Guid.Empty;
        await using (var siembra = Contexto(_propietario.Id))
        {
            var roles = await siembra.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(siembra, gestor, _propietario.Id, roles[Roles.GestorCae]);
            var centro = new Centro(_cliente, _cliente, "Otro Centro de trabajo del titular");
            siembra.Centros.Add(centro);
            await siembra.SaveChangesAsync();
            centroB = centro.Id;
            var abierto = ContratoAcceso.Crear(_cliente, centroB, _contratista, hoy.AddDays(-10), null, null);
            iniciada = abierto.AnadirParticipacion(_segundaContratista, hoy.AddDays(-2)).Id;
            futura = abierto.AnadirParticipacion(_otroCliente, hoy.AddDays(2)).Id;
            siembra.ContratosAcceso.Add(abierto);
            contrato = abierto.Id;

            var ahora = DateTime.UtcNow;
            var ambitoOperacion = cartera switch
            {
                "operación de su Cliente empresarial" => AmbitoAsignacion.DeRelacionCliente(_cliente),
                "operación de otro Cliente empresarial" => AmbitoAsignacion.DeRelacionCliente(_otroCliente),
                "operación de otro Centro del mismo Cliente" => new AmbitoAsignacion(CentroId: _centro),
                _ => AmbitoAsignacion.Universal
            };
            var ambitoCartera = cartera switch
            {
                "cartera de otro Centro del mismo Cliente" => new AmbitoAsignacion(CentroId: _centro),
                "cartera de ese mismo Centro" => new AmbitoAsignacion(CentroId: centroB),
                _ => AmbitoAsignacion.Universal
            };
            if (cartera != "sin cartera")
            {
                var operacion = ambitoOperacion == AmbitoAsignacion.Universal
                    ? AsignacionOperacion.Raiz(_propietario.Id, ServicioCae.Outbound, ahora.AddDays(-2), ahora)
                    : AsignacionOperacion.Interna(_propietario.Id, ServicioCae.Outbound, ambitoOperacion, ahora.AddDays(-2), null, ahora);
                var fila = AsignacionCartera.Interna(operacion, gestor, ambitoCartera, ahora.AddDays(-1), null, ahora);
                siembra.AddRange(operacion, fila);
                asignacion = fila.Id;
            }
            await siembra.SaveChangesAsync();
        }
        (await VeElCentroAsync()).Should().Be(loVeia, "control: el alcance con el Centro vigente");

        await using (var baja = Contexto(_propietario.Id))
        {
            foreach (var centro in await baja.Centros.Where(c => c.Id == _centro || c.Id == centroB).ToListAsync())
                centro.MarcarComoEliminado(_administrador);
            if (cartera == "cartera retirada después de la baja")
                (await baja.AsignacionesCartera.SingleAsync(c => c.Id == asignacion)).Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
            await baja.SaveChangesAsync();
        }

        var termina = loVeia && cartera != "cartera retirada después de la baja";
        Comprobar(await TerminarAsync("anular", _propietario.Id, gestor, Roles.GestorCae));
        Comprobar(await TerminarAsync("retirar", _propietario.Id, gestor, Roles.GestorCae));
        Comprobar(await TerminarAsync("finalizar", _propietario.Id, gestor, Roles.GestorCae));
        foreach (var accion in new[] { "anular", "retirar", "finalizar" })
            (await TerminarAsync(accion, _ajeno.Id, _administradorAjeno, Roles.Administrador)).Error.Should().Be(ContratoAccesoErrores.NoEncontrado);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var final = await lectura.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones).SingleAsync(c => c.Id == contrato);
        final.FechaCierreReal.Should().Be(termina ? hoy : null);
        final.Participaciones.Single(p => p.Id == iniciada).Estado.Should().Be(termina ? EstadoParticipacionContrato.Retirada : EstadoParticipacionContrato.Activa);
        final.Participaciones.Single(p => p.Id == futura).Estado.Should().Be(termina ? EstadoParticipacionContrato.Anulada : EstadoParticipacionContrato.Activa);

        void Comprobar(Result resultado)
        {
            if (termina)
                resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : string.Empty);
            else
                resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        }

        async Task<bool> VeElCentroAsync()
        {
            await using var db = Contexto(_propietario.Id, gestor);
            var usuario = new CurrentUserServiceFalso(gestor, Roles.GestorCae, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
            var alcance = new AlcanceDatosService(db, usuario, new TenantActualAmbiental { TenantId = _propietario.Id }, new SesionPrivilegiadaAusente());
            return await alcance.ClienteVisibleAsync(_cliente) && await alcance.CentroVisibleAsync(centroB);
        }

        async Task<Result> TerminarAsync(string accion, Guid tenantId, Guid usuarioId, string rol)
        {
            await using var db = Contexto(tenantId, usuarioId);
            var usuario = new CurrentUserServiceFalso(usuarioId, rol, tenantId, papel: PapelActivo.TenantDeOrigen);
            var tenant = new TenantActualAmbiental { TenantId = tenantId };
            var alcance = new AlcanceDatosService(db, usuario, tenant, new SesionPrivilegiadaAusente());
            var permiso = new AutorizacionInbound(usuario);
            var repositorio = new ContratoAccesoRepository(db);
            var tx = new TransaccionDeComando(db);
            await using var control = Contexto(_propietario.Id, _administrador);
            var version = await control.ContratosAcceso.Where(c => c.Id == contrato).Select(c => c.Version).SingleAsync();
            return accion switch
            {
                "anular" => await new AnularParticipacionContratoAccesoCommandHandler(
                    repositorio, alcance, db, usuario, tenant, TimeProvider.System, permiso, tx, alcance, db).Handle(new(contrato, futura, version), default),
                "retirar" => await new RetirarParticipacionContratoAccesoCommandHandler(
                    repositorio, alcance, db, usuario, tenant, TimeProvider.System, permiso, tx, alcance, db).Handle(new(contrato, iniciada, hoy, version), default),
                _ => await new CerrarContratoAccesoCommandHandler(repositorio, alcance, db, permiso,
                    new BandejaSalidaEventos(db, TimeProvider.System), TimeProvider.System, tx, alcance, db).Handle(new(contrato, hoy, version), default)
            };
        }
    }
}
