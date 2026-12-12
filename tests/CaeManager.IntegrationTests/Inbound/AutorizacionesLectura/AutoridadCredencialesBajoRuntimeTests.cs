using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Identity;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Fact]
    public async Task Una_credencial_sostenida_solo_por_contratos_no_visibles_no_se_modifica()
    {
        using var peticion = AmbitoPeticionInbound.Abrir();
        // Q25. Basta la Asignación de Operación Inbound vigente, sin Asignación de Cartera.
        var inicial = await EmitirParaAnaAsync();
        var usuario = GestorInbound(_usuarioLector);
        await using (var db = Contexto(_lector.Id, usuarioActual: usuario))
        {
            var gestion = new OperacionesCredencial(db, _lector.Id, usuario);
            var consulta = await gestion.ConsultarAsync(_vigente.Id);
            consulta.Should().NotBeNull();
            var fila = consulta!.Trabajadores.Should().ContainSingle().Which;
            fila.TrabajadorOrigenId.Should().Be(_ana);
            fila.Credencial!.Id.Should().Be(inicial.Id);
            fila.Credencial.Version.Should().Be(inicial.Version);
            fila.PuedeRegenerar.Should().BeTrue();
            fila.PuedeRevocar.Should().BeTrue();
        }

        // La fila sigue visible para PostgreSQL. Falta la señal de Asignación de Operación que da el ámbito efectivo.
        var sinOperacion = GestorInbound(_usuarioLector, porOperacion: false);
        await using (var db = Contexto(_lector.Id, usuarioActual: sinOperacion))
        {
            (await db.CredencialesAcceso.AsNoTracking().AnyAsync(c => c.Id == inicial.Id)).Should().BeTrue();
            await ComprobarDenegacionesAsync(new OperacionesCredencial(db, _lector.Id, sinOperacion));
        }

        var otro = new CurrentUserServiceFalso(_usuarioOtroLector, Roles.Administrador, _otroLector.Id, papel: PapelActivo.TenantDeOrigen);
        await using (var db = Contexto(_otroLector.Id, usuarioActual: otro))
        {
            var gestion = new OperacionesCredencial(db, _otroLector.Id, otro);
            (await gestion.ConsultarAsync(_deOtroLector.Id)).Should().NotBeNull();
            await ComprobarDenegacionesAsync(gestion);
        }

        await using var lectura = Contexto(_lector.Id, usuarioActual: usuario);
        var final = await lectura.CredencialesAcceso.SingleAsync();
        final.Id.Should().Be(inicial.Id);
        final.Version.Should().Be(inicial.Version);
        final.Serie.Should().Be(inicial.Serie);
        final.Estado.Should().Be(EstadoCredencialAcceso.Emitida);
        await using var ajeno = Contexto(_otroLector.Id, usuarioActual: otro);
        (await ajeno.CredencialesAcceso.AnyAsync()).Should().BeFalse();

        async Task ComprobarDenegacionesAsync(OperacionesCredencial gestion)
        {
            (await gestion.ConsultarAsync(_vigente.Id)).Should().BeNull();
            // Ni siquiera debe revelar que el Trabajador ya tiene una credencial emitida.
            Denegado(await gestion.EmitirAsync(_contratista.Id, _ana));
            Denegado(await gestion.RegenerarAsync(inicial));
            Denegado(await gestion.RevocarAsync(inicial));
        }

        static void Denegado(Result resultado)
        {
            resultado.EsExitoso.Should().BeFalse();
            resultado.Error.Codigo.Should().Be(CredencialAccesoErrores.NoEncontrada.Codigo);
        }
    }
}
