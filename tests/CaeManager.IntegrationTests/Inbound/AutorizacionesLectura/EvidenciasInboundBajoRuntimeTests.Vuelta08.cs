using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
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
    [InlineData("plantilla")]
    [InlineData("inclusion")]
    [InlineData("no-apto")]
    public async Task Vuelta08_El_guion_se_detiene_y_conserva_los_datos_si_no_puede_garantizar_la_decision(string caso)
    {
        async Task ComprobarAsync()
        {
            // El guion exige el esquema 08. La siembra y la lectura bajo runtime usan
            // el modelo actual, incluidas las columnas de revisión añadidas después.
            await using var propietario = ContextoDeMigracion();
            var migrador = propietario.GetService<IMigrator>();
            await RevocarSinEleccionAsync();
            await migrador.MigrateAsync("20261229010405_AnadeDestinatarioDocumentoInbound");
            try
            {
                await GuionesVueltaInbound.EjecutarAsync(_cadena, "08-antes-de-volver.sql");
            }
            finally
            {
                await migrador.MigrateAsync();
                await OtorgarDeNuevoAsync();
            }
        }

        await ComprobarAsync();
        var conclusion = caso == "no-apto" ? ConclusionAptitud.NoApto : ConclusionAptitud.Apto;
        var id = await ConclusionAsync(conclusion, rechazada: false);
        if (caso != "no-apto")
        {
            await ComprobarAsync();
            await using var contexto = Contexto(_lector.Id, _usuarioLector);
            var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoAptitudX);
            if (caso == "plantilla")
            {
                await PedidosDelCentroDePrueba.RetirarAsync(contexto, _contrato.CentroId);
                var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
                plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
                    OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, true, null,
                    DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro));
                contexto.PlantillasRequisitos.Add(plantilla);
            }
            else
            {
                contexto.AjustesRequisitoContrato.Add(AjusteRequisitoContrato.Incluir(
                    _contrato.Id, tipo, new AtributosInclusionRequisito(ModoVigenciaRequisito.LaPoneElDocumento,
                        null, null, true, TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.EspecificoTce),
                    "Exigencia del contrato", _usuarioLector, _hoy, null, _hoy));
            }
            await contexto.SaveChangesAsync();
        }

        (await FluentActions.Awaiting(ComprobarAsync).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be("P0801");
        await using var lectura = Contexto(_lector.Id, _usuarioLector);
        (await lectura.EvidenciasInbound.SingleAsync(e => e.Id == id)).ConclusionAptitud.Should().Be(conclusion);
    }
}
