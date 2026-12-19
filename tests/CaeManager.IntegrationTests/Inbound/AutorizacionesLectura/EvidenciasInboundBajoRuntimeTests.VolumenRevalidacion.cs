using System.Diagnostics;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    [Fact]
    public async Task RevalidacionB23_volumen_del_Tenant_TEC_solo_proyecta_el_nivel_de_cada_original()
    {
        var primera = await AbrirRevalidacionAsync();
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var participacion = await db.Set<ParticipacionContratoAcceso>().SingleAsync(p => p.Id == primera.ParticipacionId);
        var tipo = await db.TiposDocumento.SingleAsync(t => t.Id == primera.TipoDocumentoId);
        var inicial = await db.EvidenciasInbound.SingleAsync(e => e.Id == primera.EvidenciaId);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var lector = new LectorVeredictosTecEnBase(tec);
        var documentos = new HashSet<Guid> { inicial.DocumentoOrigenId };

        async Task MedirAsync(int niveles)
        {
            var filas = await lector.VeredictosAsync();
            var tiempos = new double[5];
            for (var i = 0; i < tiempos.Length; i++)
            {
                var inicio = Stopwatch.GetTimestamp();
                filas = await lector.VeredictosAsync();
                tiempos[i] = Stopwatch.GetElapsedTime(inicio).TotalMilliseconds;
            }
            var visibles = filas.Where(f => f.ContratoAccesoId == _contrato.Id).ToArray();
            visibles.Select(f => f.DocumentoOrigenId).Should().BeEquivalentTo(documentos);
            foreach (var fila in visibles)
            {
                var revision = fila.Revisiones.Should().ContainSingle().Which;
                revision.RequisitoId.Should().Be(primera.RequisitoId);
                revision.Estado.Should().Be(EstadoRevisionNivelTec.Pendiente);
            }
            _salida?.WriteLine($"X-2. Originales {documentos.Count}, niveles {niveles}. Mediana de cinco lecturas {tiempos.Order().ElementAt(2):F2} ms.");
        }

        await MedirAsync(1);
        var altas = new List<EvidenciaInbound>();
        var originales = await CrearOriginalesLegiblesAsync(249);
        for (var i = 1; i < 250; i++)
        {
            var documento = originales[i - 1];
            documentos.Add(documento);
            altas.Add(EvidenciaInbound.Registrar(new(_contrato.Id, _contratista.Id, documento, inicial.AutorizacionId),
                tipo.Id, new(_ana, "Ana", null), inicial.FechaEmision, inicial.FechaVencimiento, false, null,
                new($"{_lector.Id:N}/{documento:N}.pdf", primera.HuellaSha256), _usuarioLector, DateTime.UtcNow, inicial.SubidoEnUtc));
        }
        db.EvidenciasInbound.AddRange(altas);
        await db.SaveChangesAsync();
        foreach (var e in altas)
            db.Add(RevalidacionRequisitoInbound.Solicitar(primera.RequisitoId, primera.RevisionId,
                participacion, e, tipo, _usuarioLector, DateTime.UtcNow));
        await db.SaveChangesAsync();
        await MedirAsync(1);

        var plantilla = await db.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.Requisitos.Any(r => r.Id == primera.RequisitoId));
        var atributos = new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12,
            null, false, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        for (var i = 1; i < 250; i++)
        {
            var otro = new TipoDocumento($"Formación adicional {i}", null, false, 10 + i, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            db.TiposDocumento.Add(otro);
            plantilla.AnadirRequisito(otro, null, atributos);
        }
        await db.SaveChangesAsync();
        await MedirAsync(250);
        await using var ajeno = Contexto(_otro.Id, _usuarioOtro);
        var sinSolicitudes = new LectorVeredictosTecEnBase(ajeno);
        (await sinSolicitudes.VeredictosAsync()).Should().BeEmpty();
        var sinFilas = new double[5];
        for (var i = 0; i < sinFilas.Length; i++)
        {
            var inicio = Stopwatch.GetTimestamp();
            var ocultas = await sinSolicitudes.VeredictosAsync();
            sinFilas[i] = Stopwatch.GetElapsedTime(inicio).TotalMilliseconds;
            ocultas.Should().BeEmpty();
        }
        _salida?.WriteLine($"X-2 sin originales propios y con 250 ajenos. Mediana de cinco lecturas {sinFilas.Order().ElementAt(2):F2} ms.");

        // Inspeccionar únicamente la búsqueda de existencia que usa la función, en la base aislada.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var estadisticas = new NpgsqlCommand("""ANALYZE public."RevalidacionesRequisitoInbound";""", conexion);
        await estadisticas.ExecuteNonQueryAsync();
        await using var plan = new NpgsqlCommand("""
            EXPLAIN (ANALYZE, BUFFERS, COSTS OFF)
            SELECT EXISTS (SELECT 1 FROM public."RevalidacionesRequisitoInbound" z WHERE z."TenantOrigenId" = @tec)
            """, conexion);
        plan.Parameters.AddWithValue("tec", _otro.Id);
        await using var lectorPlan = await plan.ExecuteReaderAsync();
        while (await lectorPlan.ReadAsync())
        {
            var linea = lectorPlan.GetString(0);
            if (linea.Contains("Scan", StringComparison.Ordinal) || linea.Contains("Buffers:", StringComparison.Ordinal))
                _salida?.WriteLine(linea);
        }
    }
}
