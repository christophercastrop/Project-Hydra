using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class ConsentimientoLecturaCommandsBajoRuntimeTests
{
    [Fact]
    public async Task Sin_identificar_la_decision_vista_no_se_cierra_ninguna_fila_vigente()
    {
        var consentimiento = await ConsentimientoVigenteAsync();
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarTce(c, u, t).Handle(new RevocarLecturaTenantTceCommand(_tce.Id), default)))
            .EsExitoso.Should().BeTrue();
        var revocacion = await RestablecimientoVistoAsync(_usuarioTec);

        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Restablecer(c, u, t).Handle(
            new RestablecerLecturaTenantTceCommand(_tce.Id, Guid.Empty), default)))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(
            new RevocarConsentimientoLecturaCommand(Guid.Empty), default)))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        (await ConsentimientoVigenteAsync()).Should().Be(consentimiento);
        (await RestablecimientoVistoAsync(_usuarioTec)).Should().Be(revocacion);
    }

    [Fact]
    public async Task Restablecer_desde_el_panorama_anterior_no_cierra_la_nueva_revocacion_del_mismo_par()
    {
        var revocar = new RevocarLecturaTenantTceCommand(_tce.Id);
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarTce(c, u, t).Handle(revocar, default)))
            .EsExitoso.Should().BeTrue();
        var antigua = await RestablecimientoVistoAsync(_usuarioTec);

        var vistaPorLaSegunda = await RestablecimientoVistoAsync(_segundaAdministradoraTec);
        vistaPorLaSegunda.Should().Be(antigua);
        (await EjecutarAsync(_tec.Id, _segundaAdministradoraTec, (c, u, t) => Restablecer(c, u, t).Handle(vistaPorLaSegunda, default)))
            .EsExitoso.Should().BeTrue();
        await LeeAsync("la segunda Administradora del Tenant TEC restableció R1");
        (await EjecutarAsync(_tec.Id, _segundaAdministradoraTec, (c, u, t) => RevocarTce(c, u, t).Handle(revocar, default)))
            .EsExitoso.Should().BeTrue();
        var nueva = await RestablecimientoVistoAsync(_segundaAdministradoraTec);
        nueva.RevocacionId.Should().NotBe(antigua.RevocacionId);

        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Restablecer(c, u, t).Handle(antigua, default));
        (await RestablecimientoVistoAsync(_usuarioTec)).Should().Be(nueva, "R2 debe seguir vigente");
        await NoLeeAsync("el panorama de R1 no permite restablecer R2");
        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
    }

    [Fact]
    public async Task Repetir_la_revocacion_global_no_revoca_un_consentimiento_nuevo_con_el_mismo_texto()
    {
        var antigua = new RevocarConsentimientoLecturaCommand(await ConsentimientoVigenteAsync());
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(antigua, default)))
            .EsExitoso.Should().BeTrue();
        await NoLeeAsync("C1 se revocó");
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Dar(c, u, t).Handle(new DarConsentimientoLecturaCommand("v1"), default)))
            .EsExitoso.Should().BeTrue();
        var nuevo = await ConsentimientoVigenteAsync();
        nuevo.Should().NotBe(antigua.ConsentimientoId);

        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(antigua, default));
        (await ConsentimientoVigenteAsync()).Should().Be(nuevo, "C2 debe seguir vigente");
        await LeeAsync("la petición sobre C1 no revoca C2");
        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
    }

    private async Task<RestablecerLecturaTenantTceCommand> RestablecimientoVistoAsync(Guid usuario)
    {
        await using var contexto = Contexto(_tec.Id, usuario);
        var panorama = await Quien(contexto, Usuario(_tec.Id, usuario)).Handle(new ObtenerQuienLeeQuery(), default);
        var fila = panorama!.TenantsTce.Single(t => t.TenantTceId == _tce.Id);
        fila.RevocacionId.Should().NotBeNull();
        return new(fila.TenantTceId, fila.RevocacionId!.Value);
    }

    private async Task<Guid> ConsentimientoVigenteAsync()
    {
        await using var contexto = Contexto(_tec.Id, _usuarioTec);
        return await contexto.ConsentimientosLecturaDocumental.Where(c => c.RevocadoEnUtc == null).Select(c => c.Id).SingleAsync();
    }
}
