using CaeManager.Domain.Empresas;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Fact]
    public async Task Revertir_propuestas_con_instantanea_anterior_a_un_alta_concurrente_se_detiene()
    {
        await using var reversion = Contexto(_contratista.Id);
        await using var tx = await reversion.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await reversion.Database.ExecuteSqlRawAsync("SELECT pg_catalog.txid_current_snapshot()");
        await using (var escritor = Contexto(_contratista.Id, _usuarioContratista))
        {
            var propia = await escritor.Empresas.SingleAsync(e => e.EsPropia && !e.EstaEliminado);
            var empresa = Empresa.CrearComoContraparte("Instalaciones", "B10380210");
            escritor.Empresas.Add(empresa);
            await escritor.SaveChangesAsync();
            escritor.Add(new PropuestaSubcontratacionTec(_lector.Id, _vigente.Id, _vigente.CentroId, propia, empresa,
                "Ana", "ana@example.org", _hoy.AddDays(1), _usuarioContratista, DateTime.UtcNow));
            await escritor.SaveChangesAsync();
        }
        var guarda = new CaeManager.Migrations.PostgreSQL.Migrations.PropuestaSubcontratacionTec().DownOperations.OfType<SqlOperation>().First();
        var fallo = await FluentActions.Awaiting(() => reversion.Database.ExecuteSqlRawAsync(guarda.Sql))
            .Should().ThrowAsync<PostgresException>();
        fallo.Which.MessageText.Should().Contain("READ COMMITTED");
        await tx.RollbackAsync();
        await using var control = Contexto(_contratista.Id, _usuarioContratista);
        (await control.Set<PropuestaSubcontratacionTec>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Propuesta_local_de_subcontratacion_exige_vinculo_y_actor_y_no_se_entrega_al_Tenant_Tce()
    {
        await using var contexto = Contexto(_contratista.Id, _usuarioContratista);
        var propia = await contexto.Empresas.SingleAsync(e => e.EsPropia && !e.EstaEliminado);
        var empresa = Empresa.CrearComoContraparte("Instalaciones", "B10380210");
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        PropuestaSubcontratacionTec Nueva(Guid? centro = null, Guid? actor = null, Guid? contrato = null, DateTime? instante = null) =>
            new(_lector.Id, contrato ?? _vigente.Id, centro ?? _vigente.CentroId, propia, empresa,
                "Ana", "ana@example.org", _hoy.AddDays(1), actor ?? _usuarioContratista, instante ?? DateTime.UtcNow);

        async Task Rechaza(PropuestaSubcontratacionTec propuesta, string codigo = "23514")
        {
            await using var otro = Contexto(_contratista.Id, _usuarioContratista);
            otro.Add(propuesta);
            var error = await FluentActions.Awaiting(() => otro.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            error.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(codigo);
        }

        await Rechaza(Nueva(actor: _usuarioLector));
        await Rechaza(Nueva(centro: Guid.NewGuid()));
        await Rechaza(Nueva(contrato: _sinVinculo.Id));
        await Rechaza(Nueva(instante: DateTime.UtcNow.AddMinutes(30)));
        var original = Nueva();
        contexto.Add(original);
        await contexto.SaveChangesAsync();
        await Rechaza(Nueva(), "23505");
        await using (var intento = Contexto(_contratista.Id, _usuarioContratista))
        {
            var pendiente = await intento.Set<PropuestaSubcontratacionTec>().SingleAsync();
            pendiente.Retirar(_usuarioContratista, DateTime.UtcNow.AddMinutes(30));
            var error = await FluentActions.Awaiting(() => intento.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            error.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be("23514");
        }

        await using var tce = Contexto(_lector.Id, _usuarioLector);
        (await tce.Set<PropuestaSubcontratacionTec>().AnyAsync()).Should().BeFalse();
        await using var segunda = Contexto(_contratista.Id, _usuarioContratista);
        var copia = await segunda.Set<PropuestaSubcontratacionTec>().SingleAsync();
        original.Retirar(_usuarioContratista, DateTime.UtcNow);
        await contexto.SaveChangesAsync();
        copia.Retirar(_usuarioContratista, DateTime.UtcNow);
        await FluentActions.Awaiting(() => segunda.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        contexto.Add(Nueva());
        await contexto.SaveChangesAsync();
        (await contexto.Set<PropuestaSubcontratacionTec>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Propuesta_de_subcontratacion_exige_un_contrato_del_Tenant_TCE_indicado_y_una_Participacion_vigente_hoy()
    {
        await using var contexto = Contexto(_contratista.Id, _usuarioContratista);
        var propia = await contexto.Empresas.SingleAsync(e => e.EsPropia && !e.EstaEliminado);
        var empresa = Empresa.CrearComoContraparte("Instalaciones", "B10380210");
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        PropuestaSubcontratacionTec Nueva(Guid tenantTce, ContratoAcceso contrato) =>
            new(tenantTce, contrato.Id, contrato.CentroId, propia, empresa, "Ana", "ana@example.org", _hoy.AddDays(1),
                _usuarioContratista, DateTime.UtcNow);
        async Task Rechaza(PropuestaSubcontratacionTec propuesta)
        {
            await using var otro = Contexto(_contratista.Id, _usuarioContratista);
            otro.Add(propuesta);
            var error = await FluentActions.Awaiting(() => otro.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            error.Which.InnerException.Should().BeOfType<PostgresException>()
                .Which.MessageText.Should().Be("La propuesta de subcontratación no está disponible.");
        }

        await Rechaza(Nueva(_lector.Id, _deOtroLector));
        // La lista del Tenant TEC enseña también las Participaciones futuras: solo la vigencia de hoy impide proponer.
        const string cambiarAlta = """UPDATE public."ParticipacionesContratoAcceso" SET "FechaAlta" = @fecha WHERE "Id" = @id""";
        var participacion = _vigente.Participaciones.Single();
        await CambiarFechaAsync(cambiarAlta, participacion.Id, _hoy.AddDays(1));
        await Rechaza(Nueva(_lector.Id, _vigente));
        await CambiarFechaAsync(cambiarAlta, participacion.Id, participacion.FechaAlta);

        contexto.AddRange(Nueva(_lector.Id, _vigente), Nueva(_otroLector.Id, _deOtroLector));
        await contexto.SaveChangesAsync();
        (await contexto.Set<PropuestaSubcontratacionTec>().Select(p => p.ContratoAccesoId).ToListAsync())
            .Should().BeEquivalentTo([_vigente.Id, _deOtroLector.Id], "las mismas propuestas valen con el Tenant TCE y la fecha correctos");
    }

    /// <summary>Cambia una fecha como propietario y sin disparadores, para que solo varíe lo que se responde ese día.</summary>
    private async Task CambiarFechaAsync(string sql, Guid id, DateOnly fecha)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await EjecutarAsync(conexion, transaccion, "SET LOCAL session_replication_role = replica");
        await using var comando = new NpgsqlCommand(sql, conexion, transaccion);
        comando.Parameters.AddWithValue("id", id);
        comando.Parameters.AddWithValue("fecha", fecha);
        (await comando.ExecuteNonQueryAsync()).Should().Be(1);
        await transaccion.CommitAsync();
    }
}
