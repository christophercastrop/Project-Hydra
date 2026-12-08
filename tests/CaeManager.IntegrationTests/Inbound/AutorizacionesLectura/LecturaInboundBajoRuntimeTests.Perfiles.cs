using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Inbound.Senales;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// IN-43b, PR 1 (<c>AnadeLecturaPerfilesDelContratoInbound</c>) sobre el fixture de X-1: <c>app_inbound_perfiles_del_contrato</c>
/// da al Tenant TCE (X) el puesto, las Actividades y los riesgos del perfil de los Trabajadores de Y asignados y confirmados en
/// el contrato, con la misma condición que la lectura de Documentos (D-6), nunca el convenio (D-7), y cada lectura deja su
/// traza en Y (DN-c). La señal <c>PerfilTrabajadorCambiado</c> avisa solo a quien leería ese perfil.
/// </summary>
public partial class LecturaInboundBajoRuntimeTests
{
    private const string Puesto = "operario-mantenimiento";

    private sealed record FilaPerfil(Guid TrabajadorId, string CodigoPuesto, string[] CodigosActividades, string[] CodigosRiesgos);

    /// <summary>Perfiles de Ana (asignada y confirmada), Eva (asignación confirmada, eliminada) y Luis (sin asignación).</summary>
    private async Task<Guid> DeclararPerfilesAsync()
    {
        await using var contexto = Contexto(_contratista.Id);
        // Luis es el único Trabajador de Y que no es Ana, Eva ni Iker (el nombre puede ir cifrado: no se filtra por él).
        var luis = await contexto.Trabajadores.Where(t => t.Id != _ana && t.Id != _eva && t.Id != _iker).Select(t => t.Id).SingleAsync();
        foreach (var trabajador in new[] { _ana, _eva, luis })
            contexto.PerfilesTrabajador.Add(PerfilTrabajador.Declarar(
                trabajador, Puesto, ["trabajos-en-altura"], ["caida-a-distinto-nivel", "riesgo-electrico"], "12345678901234"));
        await contexto.SaveChangesAsync();
        return luis;
    }

    private async Task<List<FilaPerfil>> PerfilesAsync(Guid tenant, Guid usuario, Guid contrato)
    {
        await using var contexto = Contexto(tenant, usuario);
        await contexto.Database.OpenConnectionAsync();
        await using var comando = contexto.Database.GetDbConnection().CreateCommand();
        comando.CommandText = "SELECT * FROM public.app_inbound_perfiles_del_contrato(@contrato)";
        comando.Parameters.Add(new NpgsqlParameter("contrato", contrato));
        await using var lector = await comando.ExecuteReaderAsync();
        var columnas = Enumerable.Range(0, lector.FieldCount).Select(lector.GetName).ToList();
        columnas.Should().Equal(["TrabajadorId", "CodigoPuesto", "CodigosActividades", "CodigosRiesgos"],
            "D-7: el convenio, la versión y cualquier otro campo del perfil no salen del Tenant TEC");
        var filas = new List<FilaPerfil>();
        while (await lector.ReadAsync())
            filas.Add(new FilaPerfil(lector.GetGuid(0), lector.GetString(1), lector.GetFieldValue<string[]>(2), lector.GetFieldValue<string[]>(3)));
        return filas;
    }

    private async Task<List<AccesoLecturaInbound>> TrazasDePerfilesAsync() =>
        (await AccesosEnElTenantPropietarioAsync()).Where(a => a.Tipo == TipoAccesoLecturaInbound.Perfiles).ToList();

    [Fact]
    public async Task Con_la_condicion_de_X1_el_Tenant_TCE_lee_solo_el_perfil_de_los_asignados_confirmados_y_deja_traza()
    {
        await DeclararPerfilesAsync();

        var filas = await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id);

        filas.Should().ContainSingle("Eva está eliminada, Iker anonimizado y sin perfil, y Luis no está asignado")
            .Which.Should().BeEquivalentTo(new FilaPerfil(_ana, Puesto, ["trabajos-en-altura"], ["caida-a-distinto-nivel", "riesgo-electrico"]));

        var traza = (await TrazasDePerfilesAsync()).Should().ContainSingle("una fila por lectura, como el Listado").Subject;
        (traza.TenantId, traza.ConsentimientoId, traza.AutorizacionId, traza.ContratoAccesoId, traza.TenantLectorId, traza.UsuarioId, traza.DocumentoId)
            .Should().Be((_contratista.Id, (Guid?)_consentimiento, (Guid?)null, _vigente.Id, _lector.Id, _usuarioLector, (Guid?)null));

        await using var lectorRuntime = Contexto(_lector.Id, _usuarioLector);
        (await lectorRuntime.PerfilesTrabajador.IgnoreQueryFilters().CountAsync())
            .Should().Be(0, "fuera de la función, la RLS sigue ocultando al Tenant TCE la tabla del Tenant TEC");
    }

    [Fact]
    public async Task Sin_consentimiento_no_hay_perfil_ni_traza()
    {
        await DeclararPerfilesAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
            consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }

        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Should().BeEmpty("D-6: sin consentimiento quedan las capas del contrato");
        (await TrazasDePerfilesAsync()).Should().BeEmpty("una lectura que no se dio no deja traza");
    }

    [Fact]
    public async Task Una_asignacion_sin_confirmar_o_un_Trabajador_anonimizado_no_dan_su_perfil()
    {
        var luis = await DeclararPerfilesAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, _vigente.Id, _vigente.CentroId, luis, _usuarioContratista, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }

        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Select(f => f.TrabajadorId)
            .Should().Equal([_ana], "la asignación de Luis está pendiente de confirmar por el Tenant TCE");

        await using (var propietario = Contexto(_contratista.Id))
        {
            var ana = await propietario.Trabajadores.SingleAsync(t => t.Id == _ana);
            ana.Anonimizar(DateTime.UtcNow);
            await propietario.SaveChangesAsync();
        }

        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Should().BeEmpty("C4: un Trabajador anonimizado no se lee");
    }

    [Fact]
    public async Task Una_asignacion_retirada_o_confirmada_en_otro_Centro_no_da_el_perfil()
    {
        var luis = await DeclararPerfilesAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var deAna = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.TrabajadorId == _ana && a.ContratoAccesoId == _vigente.Id);
            deAna.Retirar(_usuarioContratista, DateTime.UtcNow);
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, _vigente.Id, Guid.NewGuid(), luis, _usuarioContratista, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }

        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id)).Should().Be(1, "control: la de Luis queda Confirmada");

        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Should().BeEmpty(
            "la asignación de Ana está retirada y la de Luis es para un Centro que no es el actual del contrato");
        (await TrazasDePerfilesAsync()).Should().ContainSingle("C1 a C3 se cumplen: la lectura se dio, sin Trabajadores");
    }

    [Fact]
    public async Task Otro_Tenant_TCE_no_lee_el_perfil_ni_por_el_contrato_ajeno_ni_por_el_suyo_sin_confirmacion()
    {
        await DeclararPerfilesAsync();

        (await PerfilesAsync(_otroLector.Id, _usuarioOtroLector, _vigente.Id)).Should().BeEmpty("el contrato es de X, no de Z");
        (await PerfilesAsync(_otroLector.Id, _usuarioOtroLector, _deOtroLector.Id)).Should().BeEmpty("Y no ha confirmado a Z ni le ha asignado nadie");
        (await PerfilesAsync(_lector.Id, _usuarioLector, _otroDestinatario.Id)).Should().BeEmpty("la asignación de Ana en ese contrato es para W");
        (await TrazasDePerfilesAsync()).Should().HaveCount(1, "solo la lectura de X por _otroDestinatario cumplió C1 a C3, aunque sin Trabajadores");
    }

    [Fact]
    public async Task La_senal_de_perfil_avisa_solo_a_quien_leeria_ese_perfil()
    {
        var luis = await DeclararPerfilesAsync();

        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            foreach (var objeto in new[] { _ana, _ana, luis, _eva, _deTrabajador })
                await tec.Database.ExecuteSqlAsync($"SELECT app_inbound_senalar({"PerfilTrabajadorCambiado"}, {objeto})");
            await tec.Database.ExecuteSqlAsync($"SELECT app_inbound_senalar({"DocumentoSubido"}, {_ana})");
        }

        await using var tce = Contexto(_lector.Id);
        var senales = await tce.SenalesInbound.Select(s => new { s.Tipo, s.ObjetoId, s.ContratoAccesoId, s.TenantOrigenId }).ToListAsync();
        senales.Should().ContainSingle("idempotente, y ni Luis (sin asignación), ni Eva (eliminada), ni un Documento, ni un Trabajador como Documento")
            .Which.Should().Be(new { Tipo = TipoSenalInbound.PerfilTrabajadorCambiado, ObjetoId = _ana, ContratoAccesoId = _vigente.Id, TenantOrigenId = _contratista.Id });

        await using var otro = Contexto(_otroLector.Id);
        (await otro.SenalesInbound.CountAsync()).Should().Be(0, "Z no leería el perfil de Ana");
    }
}
