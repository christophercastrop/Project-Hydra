using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    [Fact]
    public async Task Solo_recibe_el_aviso_la_cuenta_activa_que_gestiona_el_otro_contrato()
    {
        var destinataria = Guid.NewGuid();
        var quienRevoca = Guid.NewGuid();
        await using (var db = Contexto(_propietario.Id))
        {
            var roles = await db.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            var sinPermiso = Guid.NewGuid();
            var inactiva = Guid.NewGuid();
            var otraCartera = Guid.NewGuid();
            Cuenta(db, quienRevoca, _propietario.Id, roles[Roles.GestorCae]);
            Cuenta(db, destinataria, _propietario.Id, roles[Roles.GestorCae]);
            Cuenta(db, sinPermiso, _propietario.Id, roles[Roles.Consulta]);
            Cuenta(db, inactiva, _propietario.Id, roles[Roles.GestorCae]);
            Cuenta(db, otraCartera, _propietario.Id, roles[Roles.GestorCae]);
            db.Users.Local.Single(u => u.Id == inactiva).Desactivar();
            db.Users.Local.Single(u => u.Id == destinataria).Idioma = IdiomaPreferido.Catalan;
            AsignarCarteras(db, _propietario.Id, _cliente, destinataria, inactiva, sinPermiso);
            AsignarCarteras(db, _propietario.Id, _otroCliente, quienRevoca, otraCartera);
            await db.SaveChangesAsync();
        }

        var evento = await PublicarAvisoAsync(_propietario.Id, quienRevoca, _contratoVigente, Guid.NewGuid());
        await EntregarAvisoAsync(_propietario.Id, _administrador, evento);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var aviso = (await lectura.NotificacionesUsuario.ToListAsync()).Should().ContainSingle().Which;
        aviso.UsuarioDestinatarioId.Should().Be(destinataria);
        aviso.UrlAccion.Should().Be($"/inbound/contratos/{_contratoVigente:D}");
        aviso.Mensaje.Should().StartWith("S’ha revocat una credencial d’accés");
    }

    [Fact]
    public async Task Sin_cartera_no_se_reenvia_el_aviso_a_Administracion()
    {
        var evento = await PublicarAvisoAsync(_propietario.Id, Guid.NewGuid(), _contratoVigente, Guid.NewGuid());
        await EntregarAvisoAsync(_propietario.Id, _administrador, evento);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        (await lectura.NotificacionesUsuario.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Retirar_la_cartera_antes_de_la_entrega_excluye_a_esa_persona_y_conserva_a_la_otra()
    {
        var retirada = Guid.NewGuid();
        var vigente = Guid.NewGuid();
        await using (var db = Contexto(_propietario.Id))
        {
            var rol = await db.Roles.Where(r => r.Name == Roles.GestorCae).Select(r => r.Id).SingleAsync();
            Cuenta(db, retirada, _propietario.Id, rol);
            Cuenta(db, vigente, _propietario.Id, rol);
            AsignarCarteras(db, _propietario.Id, _cliente, retirada, vigente);
            await db.SaveChangesAsync();
        }
        var evento = await PublicarAvisoAsync(_propietario.Id, _administrador, _contratoVigente, Guid.NewGuid());
        await using (var db = Contexto(_propietario.Id))
        {
            var cartera = await db.AsignacionesCartera.SingleAsync(c => c.UsuarioId == retirada);
            cartera.Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        await EntregarAvisoAsync(_propietario.Id, _administrador, evento);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        (await lectura.NotificacionesUsuario.Select(n => n.UsuarioDestinatarioId).ToListAsync()).Should().Equal(vigente);
    }

    [Fact]
    public async Task Dos_contratos_y_una_reentrega_dejan_un_solo_aviso_por_persona_y_nunca_a_quien_revoca()
    {
        var destinataria = Guid.NewGuid();
        await using (var db = Contexto(_propietario.Id))
        {
            var rol = await db.Roles.Where(r => r.Name == Roles.GestorCae).Select(r => r.Id).SingleAsync();
            Cuenta(db, destinataria, _propietario.Id, rol);
            AsignarCarteras(db, _propietario.Id, _cliente, destinataria, _administrador);
            await db.SaveChangesAsync();
        }
        var credencial = Guid.NewGuid();
        var primero = await PublicarAvisoAsync(_propietario.Id, _administrador, _contratoVigente, credencial);
        var segundo = await PublicarAvisoAsync(_propietario.Id, _administrador, _contratoCaducado, credencial);
        await EntregarAvisoAsync(_propietario.Id, _administrador, primero);
        await EntregarAvisoAsync(_propietario.Id, _administrador, primero);
        await EntregarAvisoAsync(_propietario.Id, _administrador, segundo);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var aviso = (await lectura.NotificacionesUsuario.ToListAsync()).Should().ContainSingle().Which;
        aviso.UsuarioDestinatarioId.Should().Be(destinataria);
        aviso.EventoOrigenId.Should().Be(credencial);
        aviso.Mensaje.Should().Be("Se ha revocado una credencial de acceso que sostiene un contrato que gestionas. Revisa si el Trabajador necesita una credencial nueva.");
    }

    [Fact]
    public async Task Cada_Tenant_TCE_solo_entrega_el_aviso_de_su_contrato_a_sus_cuentas()
    {
        await using (var db = Contexto(_propietario.Id))
        {
            // Una fila incoherente no convierte en cuenta propia a una persona de otra organización.
            AsignarCarteras(db, _propietario.Id, _cliente, _administrador, _administradorAjeno);
            await db.SaveChangesAsync();
        }
        await using (var db = Contexto(_ajeno.Id))
        {
            var contrato = await db.ContratosAcceso.SingleAsync(c => c.Id == _contratoAjeno);
            AsignarCarteras(db, _ajeno.Id, contrato.ClienteEmpresarialId, _administradorAjeno);
            await db.SaveChangesAsync();
        }

        var propio = await PublicarAvisoAsync(_propietario.Id, Guid.NewGuid(), _contratoVigente, Guid.NewGuid());
        var ajeno = await PublicarAvisoAsync(_ajeno.Id, Guid.NewGuid(), _contratoAjeno, Guid.NewGuid());
        await EntregarAvisoAsync(_ajeno.Id, _administradorAjeno, propio);
        await EntregarAvisoAsync(_propietario.Id, _administrador, propio);
        await EntregarAvisoAsync(_ajeno.Id, _administradorAjeno, ajeno);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        await using var otra = Contexto(_ajeno.Id, _administradorAjeno);
        var aviso = (await lectura.NotificacionesUsuario.ToListAsync()).Should().ContainSingle().Which;
        var avisoAjeno = (await otra.NotificacionesUsuario.ToListAsync()).Should().ContainSingle().Which;
        (aviso.UsuarioDestinatarioId, aviso.EventoOrigenId).Should().Be((_administrador, (Guid?)propio.AgregadoId));
        (avisoAjeno.UsuarioDestinatarioId, avisoAjeno.EventoOrigenId).Should().Be((_administradorAjeno, (Guid?)ajeno.AgregadoId));
    }

    private static void AsignarCarteras(CaeManagerDbContext db, Guid tenant, Guid clienteEmpresarial, params Guid[] personas)
    {
        var ahora = DateTime.UtcNow;
        var desde = ahora.AddDays(-1);
        var operacion = AsignacionOperacion.Interna(tenant, ServicioCae.Outbound,
            AmbitoAsignacion.DeRelacionCliente(clienteEmpresarial), desde, null, ahora);
        db.AsignacionesOperacion.Add(operacion);
        foreach (var persona in personas)
            db.AsignacionesCartera.Add(AsignacionCartera.Interna(operacion, persona, AmbitoAsignacion.Universal, desde, null, ahora));
    }

    private async Task<EventoBandejaSalidaLeido> PublicarAvisoAsync(Guid tenant, Guid actor, Guid contrato, Guid credencial)
    {
        await using var db = Contexto(tenant);
        new BandejaSalidaEventos(db, TimeProvider.System).Registrar(new CredencialRevocadaEnOtroAmbito(credencial, contrato, actor));
        await db.SaveChangesAsync();
        var evento = db.EventosBandejaSalida.Local.Single();
        return new(evento.Id, evento.Tipo, evento.VersionEsquema, evento.AgregadoId, evento.Payload, evento.OcurridoEnUtc);
    }

    private async Task EntregarAvisoAsync(Guid tenant, Guid usuario, EventoBandejaSalidaLeido evento)
    {
        await using var db = Contexto(tenant, usuario);
        var directorio = new DirectorioUsuariosTenant(null!, null!, new TenantActualAmbiental { TenantId = tenant },
            new PuertaAccesoDatos(), db, null!);
        var suscriptor = new SuscriptorAvisoCredencialRevocada(db, directorio);
        suscriptor.Atiende(evento.Tipo).Should().BeTrue();
        await suscriptor.ProcesarAsync(evento, CancellationToken.None);
        await db.SaveChangesAsync();
    }
}
