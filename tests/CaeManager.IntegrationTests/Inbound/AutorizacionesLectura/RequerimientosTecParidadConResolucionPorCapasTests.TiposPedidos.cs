using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// La tercera escritura de la regla, <c>app_inbound_tipos_pedidos_del_contrato</c>, que decide qué Documentos lee el Tenant TCE,
/// contra la misma resolución del dominio y la misma siembra: por contrato, entidad y Trabajador, los nombres normalizados de los
/// tipos que se piden. Única diferencia, a propósito: la base no cuenta un requisito cuyo tipo propio está archivado.
/// </summary>
public partial class RequerimientosTecParidadConResolucionPorCapasTests
{
    private async Task<List<string>> TiposPedidosEnLaBaseAsync(Guid contrato, EntidadRequisito entidad, Guid? sujeto)
    {
        // Como propietario: nadie más puede ejecutar la auxiliar.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            "SELECT entidad, nombre_normalizado, sujetos_exentos FROM public.app_inbound_tipos_pedidos_del_contrato(@tce, @contrato, @hoy)",
            conexion);
        orden.Parameters.AddWithValue("tce", _tce.Id);
        orden.Parameters.AddWithValue("contrato", contrato);
        orden.Parameters.AddWithValue("hoy", _hoy);
        var nombres = new List<string>();
        await using var filas = await orden.ExecuteReaderAsync();
        while (await filas.ReadAsync())
        {
            var exentos = filas.GetFieldValue<Guid[]>(2);
            if (filas.GetString(0) == entidad.ToString() && !(sujeto is { } id && exentos.Contains(id)))
                nombres.Add(filas.GetString(1));
        }

        return nombres.Distinct().ToList();
    }

    private static List<string> TiposPedidosEnElDominio(DatosTce datos, ContratoAcceso contrato,
        EntidadRequisito entidad, Guid? sujeto) =>
        ResolverContrato(datos, contrato, entidad, sujeto)
            .Where(r => !datos.Exigencias.Tipo(r.TipoDocumentoId)!.Archivado)
            .SelectMany(r => r.Niveles).SelectMany(n => n.TiposQueLoCubren)
            .Select(t => datos.Exigencias.Tipo(t)!.Nombre.Trim().ToLowerInvariant()).Distinct().ToList();

    [Theory]
    [InlineData(null)]
    [InlineData("equivalente activo")]
    [InlineData("equivalencia activa")]
    public async Task La_base_da_lectura_a_los_mismos_tipos_que_pide_la_resolucion(string? archivado)
    {
        if (archivado is not null)
        {
            await using var contexto = Contexto(_tce.Id);
            var tipoId = _tipos[archivado];
            (await contexto.TiposDocumento.SingleAsync(t => t.Id == tipoId)).Archivar(null);
            await contexto.SaveChangesAsync();
        }

        var comparados = 0;
        foreach (var (tenantTec, trabajadores) in new[]
                 {
                     (_tec.Id, new Guid?[] { null, _pilar, _jorge }),
                     (_otroTec.Id, new Guid?[] { null, _trabajadorOtroTec }),
                 })
        {
            var datos = await CargarComoTceAsync(tenantTec);
            foreach (var contrato in datos.Contratos)
            {
                var casos = trabajadores.Select(t => (Entidad: EntidadRequisito.Trabajador, Sujeto: t))
                    .Prepend((Entidad: EntidadRequisito.Empresa, Sujeto: (Guid?)null));
                foreach (var (entidad, sujeto) in casos)
                {
                    var enElDominio = TiposPedidosEnElDominio(datos, contrato, entidad, sujeto);
                    (await TiposPedidosEnLaBaseAsync(contrato.Id, entidad, sujeto)).Should().BeEquivalentTo(enElDominio,
                        "contrato {0}, {1}, sujeto {2}", contrato.Id, entidad, sujeto);
                    comparados += enElDominio.Count;
                }
            }
        }

        comparados.Should().BePositive("control: la siembra pide tipos");
    }

    [Fact]
    public async Task Los_casos_que_distinguen_la_regla_dan_lo_esperado_en_la_base()
    {
        // Control de la comparación: si las dos reglas se equivocaran igual, la paridad no lo vería.
        var delTrabajador = await TiposPedidosEnLaBaseAsync(_espana, EntidadRequisito.Trabajador, null);
        delTrabajador.Should().Contain(["tipo equivalencia activa", "tipo equivalente activo", "tipo incluido", "tipo riesgo validado"])
            .And.NotContain(["tipo equivalente retirado", "tipo incluido futuro", "tipo riesgo propuesto", "tipo plantilla inactiva",
                "tipo requisito retirado", "tipo cliente ajeno"]);

        (await TiposPedidosEnLaBaseAsync(_francia, EntidadRequisito.Empresa, null)).Should().Contain("tipo extranjero")
            .And.NotContain("tipo nacional");
        (await TiposPedidosEnLaBaseAsync(_sinEmpezar, EntidadRequisito.Trabajador, null)).Should().NotContain("tipo actividad",
            "las Actividades de un contrato que aún no ha empezado no cuentan");
    }

    [Fact]
    public async Task Una_edicion_solo_para_altas_posteriores_no_cambia_los_tipos_de_los_contratos_ya_dados_de_alta()
    {
        foreach (var (clave, destinatario) in new[]
                 {
                     ("empresa todos", DestinatarioRequisito.Extranjeros), ("extranjero", DestinatarioRequisito.Todos),
                 })
        {
            // Una edición por guardado, como el Command.
            await using var escritura = Contexto(_tce.Id);
            var requisitoId = _requisitos[clave];
            var tipoId = _tipos[clave];
            var plantilla = await escritura.PlantillasRequisitos.Include(p => p.Requisitos)
                .SingleAsync(p => p.Requisitos.Any(r => r.Id == requisitoId));
            plantilla.EditarRequisitoParaAltasPosteriores(requisitoId,
                await escritura.TiposDocumento.SingleAsync(t => t.Id == tipoId), null, Basicos with { SePideA = destinatario })
                .Should().BeTrue();
            await escritura.SaveChangesAsync();
        }

        var datos = await CargarComoTceAsync(_tec.Id);
        var espana = datos.Contratos.Single(c => c.Id == _espana);
        TiposPedidosEnElDominio(datos, espana, EntidadRequisito.Empresa, null).Should().Contain("tipo empresa todos")
            .And.NotContain("tipo extranjero");
        foreach (var contrato in datos.Contratos)
            (await TiposPedidosEnLaBaseAsync(contrato.Id, EntidadRequisito.Empresa, null)).Should().BeEquivalentTo(
                TiposPedidosEnElDominio(datos, contrato, EntidadRequisito.Empresa, null), "contrato {0}", contrato.Id);
    }
}
