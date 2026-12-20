using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.Inbound.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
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
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Dar(c, u, t).Handle(Solicitud(), default)))
            .EsExitoso.Should().BeTrue();
        var nuevo = await ConsentimientoVigenteAsync();
        nuevo.Should().NotBe(antigua.ConsentimientoId);

        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(antigua, default));
        (await ConsentimientoVigenteAsync()).Should().Be(nuevo, "C2 debe seguir vigente");
        await LeeAsync("la petición sobre C1 no revoca C2");
        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
    }

    /// <summary>
    /// Carrera real bajo <c>cae_app_runtime</c>: la primera Administradora lee la revocación vista; antes de que guarde, la
    /// segunda la restablece y confirma. El UPDATE de la primera choca con la fila ya cerrada (el disparador
    /// <c>revocacion_lectura_tce_inmutable</c> o, si la política la excluye, cero filas) y responde
    /// <see cref="ConsentimientoLecturaErrores.DecisionCambiada"/>, no una excepción ni «sin revocación».
    /// </summary>
    [Fact]
    public async Task La_carrera_entre_leer_y_guardar_un_restablecimiento_acaba_en_decision_cambiada()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarTce(c, u, t).Handle(new RevocarLecturaTenantTceCommand(_tce.Id), default)))
            .EsExitoso.Should().BeTrue();
        var vista = await RestablecimientoVistoAsync(_usuarioTec);

        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Restablecer(c, u, t,
            new RepositorioQueCierraEntreLecturaYGuardado(new ConsentimientoLecturaRepository(c), async () =>
                (await EjecutarAsync(_tec.Id, _segundaAdministradoraTec, (c2, u2, t2) => Restablecer(c2, u2, t2).Handle(vista, default)))
                    .EsExitoso.Should().BeTrue("la segunda Administradora gana la carrera")))
            .Handle(vista, default));

        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        (await CerradaPorAsync("RevocacionesLecturaTenantTce", "RestablecidaPorUsuarioId", vista.RevocacionId))
            .Should().Be(_segundaAdministradoraTec, "la fila se cerró una sola vez, por quien ganó");
        await LeeAsync("el restablecimiento de la segunda Administradora sigue en pie");
    }

    [Fact]
    public async Task La_carrera_entre_leer_y_guardar_una_revocacion_global_acaba_en_decision_cambiada()
    {
        var vista = new RevocarConsentimientoLecturaCommand(await ConsentimientoVigenteAsync());

        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t,
            new RepositorioQueCierraEntreLecturaYGuardado(new ConsentimientoLecturaRepository(c), async () =>
                (await EjecutarAsync(_tec.Id, _segundaAdministradoraTec, (c2, u2, t2) => RevocarGlobal(c2, u2, t2).Handle(vista, default)))
                    .EsExitoso.Should().BeTrue("la segunda Administradora gana la carrera")))
            .Handle(vista, default));

        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        (await CerradaPorAsync("ConsentimientosLecturaDocumental", "RevocadoPorUsuarioId", vista.ConsentimientoId))
            .Should().Be(_segundaAdministradoraTec, "la fila se cerró una sola vez, por quien ganó");
        await NoLeeAsync("la revocación de la segunda Administradora sigue en pie");
    }

    /// <summary>Quién cerró la fila, leído como propietario y sin RLS: el resultado no depende del contexto firmado.</summary>
    private async Task<Guid?> CerradaPorAsync(string tabla, string columna, Guid id)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""SELECT "{columna}" FROM public."{tabla}" WHERE "Id" = @id""", conexion);
        comando.Parameters.AddWithValue("id", id);
        return await comando.ExecuteScalarAsync() as Guid?;
    }

    /// <summary>
    /// El repositorio real, pero entre la lectura de la fila vista y la vuelta al handler deja pasar otra petición completa
    /// (otro contexto, otra conexión, ya confirmada): así la carrera es determinista.
    /// </summary>
    private sealed class RepositorioQueCierraEntreLecturaYGuardado(IConsentimientoLecturaRepository real, Func<Task> otraPeticion)
        : IConsentimientoLecturaRepository
    {
        public async Task<ConsentimientoLecturaDocumental?> ObtenerConsentimientoAsync(Guid consentimientoId, CancellationToken cancellationToken = default)
        {
            var fila = await real.ObtenerConsentimientoAsync(consentimientoId, cancellationToken);
            await otraPeticion();
            return fila;
        }

        public async Task<RevocacionLecturaTenantTce?> ObtenerRevocacionAsync(Guid revocacionId, CancellationToken cancellationToken = default)
        {
            var fila = await real.ObtenerRevocacionAsync(revocacionId, cancellationToken);
            await otraPeticion();
            return fila;
        }

        public Task<ConsentimientoLecturaDocumental?> ObtenerConsentimientoSinRevocarAsync(CancellationToken cancellationToken = default) =>
            real.ObtenerConsentimientoSinRevocarAsync(cancellationToken);

        public void AgregarConsentimiento(ConsentimientoLecturaDocumental consentimiento) => real.AgregarConsentimiento(consentimiento);

        public Task TomarCandadoDeDecisionAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            real.TomarCandadoDeDecisionAsync(tenantId, cancellationToken);

        public Task<bool> HuboConsentimientoDeVersionAsync(string versionTexto, CancellationToken cancellationToken = default) =>
            real.HuboConsentimientoDeVersionAsync(versionTexto, cancellationToken);

        public Task<bool> ContinuoSinAutorizarAsync(string versionTexto, CancellationToken cancellationToken = default) =>
            real.ContinuoSinAutorizarAsync(versionTexto, cancellationToken);

        public void AgregarContinuacion(ContinuacionSinAutorizacion continuacion) => real.AgregarContinuacion(continuacion);

        public Task<RevocacionLecturaTenantTce?> ObtenerRevocacionVigenteAsync(Guid tenantTceId, CancellationToken cancellationToken = default) =>
            real.ObtenerRevocacionVigenteAsync(tenantTceId, cancellationToken);

        public void AgregarRevocacion(RevocacionLecturaTenantTce revocacion) => real.AgregarRevocacion(revocacion);

        public Task<bool> TieneRelacionPropiaConTenantTceAsync(Guid tenantTceId, CancellationToken cancellationToken = default) =>
            real.TieneRelacionPropiaConTenantTceAsync(tenantTceId, cancellationToken);
    }

    private async Task<RestablecerLecturaTenantTceCommand> RestablecimientoVistoAsync(Guid usuario)
    {
        await using var contexto = Contexto(_tec.Id, usuario);
        var panorama = await Quien(contexto, Usuario(_tec.Id, usuario), _tec.Id).Handle(new ObtenerQuienLeeQuery(), default);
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
