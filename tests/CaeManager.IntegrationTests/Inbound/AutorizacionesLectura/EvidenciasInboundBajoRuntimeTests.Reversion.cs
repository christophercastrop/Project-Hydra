using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    [Theory]
    [InlineData(true, "CK_Reversion_SinRevisionVeredicto")]
    [InlineData(false, "CK_Reversion_SinRevisionEvidencia")]
    public async Task La_bajada_conserva_la_revision_incluso_sin_fallos(bool previo, string restriccion)
    {
        Guid id;
        if (previo)
        {
            await using var app = Contexto(_lector.Id, _usuarioLector);
            var objeto = new VeredictoInbound.Objeto(_contrato.Id, _contratista.Id, _formacion, HuellaOriginal,
                _tipoFormacionX, _hoy, null)
            { Revision = new(FallosValidacionInbound.Identidad, true) };
            var veredicto = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _usuarioLector, DateTime.UtcNow);
            app.VeredictosInbound.Add(veredicto);
            await app.SaveChangesAsync();
            id = veredicto.Id;
        }
        else
            id = await RegistrarAsync(_formacion, _tipoFormacionX);

        await using var db = ContextoDeMigracion();
        var migrador = db.GetService<IMigrator>();
        const string revision = "20261229020800_FijaRevisionDocumental";
        await RevocarSinEleccionAsync();
        await migrador.MigrateAsync(revision);
        var bajar = () => migrador.MigrateAsync("20261229020700_CotejaAsignacionPendiente");
        var error = (await bajar.Should().ThrowAsync<PostgresException>()).Which;
        (error.SqlState, error.ConstraintName).Should().Be((PostgresErrorCodes.CheckViolation, restriccion));
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(revision);
        await using var lector = Contexto(_lector.Id, _usuarioLector);
        if (previo)
            (await lector.VeredictosInbound.AnyAsync(v => v.Id == id && v.IdentidadConfirmada == true
                && v.CriteriosIncumplidos == FallosValidacionInbound.Identidad)).Should().BeTrue();
        else
            (await lector.EvidenciasInbound.AnyAsync(e => e.Id == id && e.IdentidadConfirmada == false
                && e.CriteriosIncumplidos == FallosValidacionInbound.Ninguno)).Should().BeTrue();
    }

    internal async Task PrepararReversionAsync(TratamientoRequisitosReingreso? tratamiento)
    {
        if (tratamiento is null)
        {
            // Una evidencia anterior a la captura de criterios ya conservaba la fecha de subida.
            await using var origen = Contexto(_contratista.Id, _usuarioContratista);
            var documento = await origen.Documentos.SingleAsync(d => d.Id == _formacion);
            await using var db = Contexto(_lector.Id, _usuarioLector);
            db.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                new(_contrato.Id, _contratista.Id, _formacion, _autorizacion), _tipoFormacionX,
                new(_ana, "Ana Pérez", "12345678Z"), documento.FechaEmision, documento.FechaVencimiento,
                false, null, new($"{_lector.Id:N}/{Guid.NewGuid():N}.pdf", HuellaOriginal),
                _usuarioLector, DateTime.UtcNow, documento.CreadoEnUtc));
            await db.SaveChangesAsync();
        }
        else
        {
            await using var db = Contexto(_lector.Id, _usuarioLector);
            var contrato = await db.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato.Id);
            var otra = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380228");
            db.Empresas.Add(otra);
            contrato.AnadirParticipacion(otra.Id, _hoy.AddDays(-6));
            await db.SaveChangesAsync();
            contrato.RetirarParticipacion(otra.Id, _hoy.AddDays(-2), _usuarioLector, DateTime.UtcNow.AddDays(-2));
            await db.SaveChangesAsync();
            contrato.AnadirParticipacion(otra.Id, _hoy, tratamiento.Value, _usuarioLector, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }
    }

    // Las pruebas de migraciones históricas solo atraviesan EP-6 con permisos sin
    // elección ya revocados. No se toca el historial ni se omite ningún Down.
    internal async Task RevocarSinEleccionAsync()
    {
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var vigente = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.RevocadoEnUtc == null);
        vigente.EmpresaPropiaElegidaId.Should().BeNull();
        vigente.Revocar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();
    }

    private async Task OtorgarDeNuevoAsync(Guid? empresaId = null)
    {
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var nuevo = ConsentimientoLecturaDocumental.Otorgar(_usuarioContratista, "v1", DateTime.UtcNow, empresaId);
        tec.ConsentimientosLecturaDocumental.Add(nuevo);
        await tec.SaveChangesAsync();
        _consentimiento = nuevo.Id;
    }

    internal static EvidenciasInboundBajoRuntimeTests DesdeBaseVacia() =>
        new(BaseDatosPostgresDePruebas.CadenaConexionDeBaseVacia());

    internal CaeManagerDbContext ContextoDeMigracion() => Contexto(_contratista.Id);
}

// Solo los casos de reversión migran desde cero. El resto de las pruebas de evidencias usa la plantilla.
public sealed class ReversionReingresoTests : IAsyncLifetime
{
    private readonly EvidenciasInboundBajoRuntimeTests _escenario = EvidenciasInboundBajoRuntimeTests.DesdeBaseVacia();

    public async Task InitializeAsync()
    {
        await using var propietario = _escenario.ContextoDeMigracion();
        await propietario.Database.MigrateAsync();
        await _escenario.InitializeAsync();
    }

    public Task DisposeAsync() => _escenario.DisposeAsync();

    [Theory]
    [InlineData(null, "CK_Reversion_SinFechaNiRevalidacion")]
    [InlineData(TratamientoRequisitosReingreso.Conservar, "CK_Reversion_SinReingreso")]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, "CK_Reversion_SinReingreso")]
    public async Task El_Down_de_reingreso_no_pierde_datos_de_otro_Tenant_aunque_no_haya_duplicados(
        TratamientoRequisitosReingreso? tratamiento, string restriccion)
    {
        await _escenario.PrepararReversionAsync(tratamiento);

        await using var propietario = _escenario.ContextoDeMigracion();
        var migrador = propietario.GetService<IMigrator>();
        const string reingreso = "20261213220000_AnadeTratamientoRequisitosReingresoInbound";
        await _escenario.RevocarSinEleccionAsync();
        await migrador.MigrateAsync(reingreso);
        var revertir = () => migrador.MigrateAsync("20261213210000_AnadeRecuentoAsignacionesPendientesInbound");
        var error = (await revertir.Should().ThrowAsync<PostgresException>()).Which;
        (error.SqlState, error.ConstraintName).Should().Be((PostgresErrorCodes.CheckViolation, restriccion));
        (await propietario.Database.GetAppliedMigrationsAsync()).Last().Should().Be(reingreso);
    }

    [Fact]
    public async Task El_Down_de_reingreso_permite_revertir_y_reaplicar_sin_datos_nuevos()
    {
        await using var propietario = _escenario.ContextoDeMigracion();
        var migrador = propietario.GetService<IMigrator>();
        const string anterior = "20261213210000_AnadeRecuentoAsignacionesPendientesInbound";
        await _escenario.RevocarSinEleccionAsync();
        await migrador.MigrateAsync(anterior);
        (await propietario.Database.GetAppliedMigrationsAsync()).Last().Should().Be(anterior);
        await migrador.MigrateAsync();
        (await propietario.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
    }
}
