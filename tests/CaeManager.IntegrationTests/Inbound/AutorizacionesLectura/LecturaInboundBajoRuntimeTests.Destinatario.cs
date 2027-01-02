using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// CA-17: un documento específico solo lo lee el Tenant TCE o el Centro para el que se hizo.
/// </summary>
public partial class LecturaInboundBajoRuntimeTests
{
    [Fact]
    public async Task Un_documento_especifico_solo_lo_lee_su_Tenant_TCE_o_el_Centro_del_contrato()
    {
        await CompatibilidadLecturaAnterior.RestaurarAsync(_cadena);
        var centro = _vigente.CentroId;
        var delTenant = await SubirEspecificoAsync(new(_lector.Id));
        var delCentro = await SubirEspecificoAsync(new(_lector.Id, centro));
        var deOtroCentro = await SubirEspecificoAsync(new(_lector.Id, Guid.NewGuid()));
        var deOtroTenant = await SubirEspecificoAsync(new(_otroLector.Id));
        // El Id de un Centro no basta: sin su Tenant TCE no es el destinatario.
        var deOtroTenantConEsteCentro = await SubirEspecificoAsync(new(_otroLector.Id, centro));

        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        var originales = await lector.DocumentosAutorizadosAsync(_vigente.Id);
        originales.Select(d => d.DocumentoId)
            .Should().BeEquivalentTo([_deEmpresa, _deTrabajador, delTenant, delCentro], "los generales no cambian");
        originales.Single(d => d.DocumentoId == _deEmpresa).AmbitoOriginal.Should().Be(AmbitoDocumentoRequisito.GeneralTec);
        originales.Single(d => d.DocumentoId == delTenant).AmbitoOriginal.Should().Be(AmbitoDocumentoRequisito.EspecificoTce);
        originales.Single(d => d.DocumentoId == delCentro).AmbitoOriginal.Should().Be(AmbitoDocumentoRequisito.EspecificoCentro);
        await ReversionInboundDePrueba.ExigirRechazoAsync(_cadena,
            new CaeManager.Migrations.PostgreSQL.Migrations.DistingueAmbitoOriginalInbound(),
            "No se puede retirar la distinción de destinatarios mientras existan específicos");
        foreach (var cadena in new[] { false, true })
        {
            var lote = (await lector.DocumentosAutorizadosAsync([_vigente.Id], cadena, default))[_vigente.Id];
            lote.Select(d => (d.DocumentoId, d.AmbitoOriginal)).Distinct().Should()
                .BeEquivalentTo(originales.Select(d => (d.DocumentoId, d.AmbitoOriginal)));
        }
        (await lector.DocumentosAutorizadosAsync([_vigente.Id], conCadenaCompleta: true, default))[_vigente.Id]
            .Select(d => d.DocumentoId).Distinct().Should().BeEquivalentTo([_deEmpresa, _deTrabajador, delTenant, delCentro]);
        (await contexto.Database.SqlQuery<Guid>(
                $"""SELECT v1."DocumentoId" AS "Value" FROM public.app_inbound_documentos_autorizados({_vigente.Id}) v1""").ToListAsync())
            .Should().BeEquivalentTo([_deEmpresa, _deTrabajador, delTenant, delCentro], "la usa la versión anterior de la aplicación");

        foreach (var propio in new[] { delTenant, delCentro })
            (await lector.ArchivoAutorizadoAsync(_vigente.Id, propio)).Should().NotBeNull();
        foreach (var ajeno in new[] { deOtroCentro, deOtroTenant, deOtroTenantConEsteCentro })
        {
            (await lector.ArchivoAutorizadoAsync(_vigente.Id, ajeno)).Should().BeNull("tampoco pidiéndolo por su identificador");
            (await contexto.Database.SqlQuery<int>(
                    $"""SELECT 1 AS "Value" FROM public.app_inbound_apertura_sombra({_vigente.Id}, {ajeno})""").ToListAsync())
                .Should().BeEmpty();
        }

        await using var delContratista = Contexto(_contratista.Id, _usuarioContratista);
        (await new LectorRequerimientosTecEnBase(delContratista).DocumentosParaOtroAsync())
            .Where(d => d.ContratoAccesoId == _vigente.Id).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo([deOtroCentro, deOtroTenant, deOtroTenantConEsteCentro], "su requerimiento no los cuenta como entregados");
    }

    [Fact]
    public async Task El_destinatario_no_cambia_y_una_version_nueva_lo_conserva()
    {
        var especifico = await SubirEspecificoAsync(new(_otroLector.Id));

        await using var contexto = Contexto(_contratista.Id, _usuarioContratista);
        await FallaAsync("CK_Documentos_DestinatarioInmutable", () => contexto.Database.ExecuteSqlAsync(
            $"""UPDATE public."Documentos" SET "DestinatarioTenantTceId" = NULL WHERE "Id" = {especifico}"""));
        await FallaAsync("CK_Documentos_DestinatarioInmutable", () => contexto.Database.ExecuteSqlAsync(
            $"""UPDATE public."Documentos" SET "DestinatarioTenantTceId" = {_lector.Id} WHERE "Id" = {_deTrabajador}"""));
        await FallaAsync("CK_Documentos_SustitutoConMismoDestinatario", () => contexto.Database.ExecuteSqlAsync(
            $"""
             UPDATE public."Documentos" SET "SustituidoPorDocumentoId" = {_deTrabajador}, "SustituidoEnUtc" = now(), "MotivoSustitucion" = 1
              WHERE "Id" = {especifico}
             """));

        var anterior = await contexto.Documentos.SingleAsync(d => d.Id == especifico);
        var nuevo = anterior.NuevoDelMismoTitular(_hoy, VigenciaDocumento.NoCaduca, "y/especifico-nuevo.pdf", null,
            AutorVersionDocumento.Persona(_usuarioContratista, _usuarioContratista));
        contexto.Documentos.Add(nuevo);
        anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        await contexto.SaveChangesAsync();

        await using var delLector = Contexto(_lector.Id, _usuarioLector);
        (await new LectorDocumentosInboundEnBase(delLector).DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId)
            .Should().NotContain(nuevo.Id, "la renovación sigue siendo de otro Tenant TCE");
    }

    [Fact]
    public async Task La_bajada_no_borra_la_eleccion_aunque_el_consentimiento_ya_este_revocado()
    {
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var permiso = await tec.ConsentimientosLecturaDocumental.SingleAsync();
        permiso.EmpresaPropiaElegidaId.Should().Be(_empresaPropia);
        permiso.Revocar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();

        await ReversionInboundDePrueba.ExigirRechazoAsync(_cadena,
            new CaeManager.Migrations.PostgreSQL.Migrations.EligeEmpresaYAdmiteEspecificosInbound(),
            "La reversión perdería la elección de Empresa o cambiaría una autorización vigente");
    }

    [Fact]
    public async Task La_base_admite_especificos_solo_para_otro_Tenant_y_no_permite_perder_el_destino()
    {
        await FallaAsync("CK_Documentos_DestinatarioCoherente", () => SubirEspecificoAsync(new(_contratista.Id)));
        (await SubirEspecificoAsync(new(_lector.Id))).Should().NotBeEmpty();
        await ReversionInboundDePrueba.ExigirRechazoAsync(_cadena,
            new CaeManager.Migrations.PostgreSQL.Migrations.EligeEmpresaYAdmiteEspecificosInbound(),
            "No se puede cerrar la subida mientras existan específicos");
    }

    private async Task<Guid> SubirEspecificoAsync(DestinatarioDocumento destinatario)
    {
        await using var contexto = Contexto(_contratista.Id, _usuarioContratista);
        var general = await contexto.Documentos.SingleAsync(d => d.Id == _deTrabajador);
        var documento = Documento.DeTrabajador(general.TrabajadorId!.Value, general.TipoDocumentoId, _hoy,
            VigenciaDocumento.NoCaduca, $"y/{Guid.NewGuid()}.pdf", autor: AutorVersionDocumento.Persona(_usuarioContratista, _usuarioContratista),
            destinatario: destinatario);
        contexto.Documentos.Add(documento);
        await contexto.SaveChangesAsync();
        return documento.Id;
    }

    private static async Task FallaAsync(string restriccion, Func<Task> escritura)
    {
        var error = (await FluentActions.Awaiting(escritura).Should().ThrowAsync<Exception>()).Which;
        (error as PostgresException ?? error.InnerException as PostgresException)!.ConstraintName.Should().Be(restriccion);
    }
}
