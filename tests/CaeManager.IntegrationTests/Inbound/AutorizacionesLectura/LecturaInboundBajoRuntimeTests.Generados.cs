using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Un PDF que la Empresa contratista genera para un Centro, si puede llevar sus datos, solo lo lee el Tenant TCE del Cliente
/// empresarial de ese Centro. La Empresa contratista sabe por la misma regla qué documentos suyos no recibe cada contrato.
/// </summary>
public partial class LecturaInboundBajoRuntimeTests
{
    private const string CifDelContrato = "B10380186";
    private const string CifDeOtro = "B10380210";

    [Theory]
    [InlineData(CifDelContrato, FuenteDatoPlantilla.ClienteRazonSocial, true)]
    [InlineData(CifDelContrato, FuenteDatoPlantilla.Manual, true)]
    [InlineData(CifDeOtro, FuenteDatoPlantilla.ClienteRazonSocial, false)]
    [InlineData(CifDeOtro, FuenteDatoPlantilla.CentroNombre, false)]
    [InlineData(CifDeOtro, FuenteDatoPlantilla.Manual, false)] // Lo escribe una persona: puede llevarlos.
    [InlineData(CifDeOtro, FuenteDatoPlantilla.Constante, false)]
    [InlineData(CifDeOtro, FuenteDatoPlantilla.TrabajadorPuesto, true)] // No lleva nada del Centro.
    [InlineData(null, FuenteDatoPlantilla.CentroNombre, false)] // Sin identificación fiscal no se sabe de quién es.
    public async Task Un_PDF_generado_para_un_Centro_solo_lo_lee_el_Tenant_TCE_de_su_Cliente_empresarial(
        string? cif, FuenteDatoPlantilla fuente, bool loLee) =>
        await ComprobarQuienLoLeeAsync(await GenerarAsync(cif, fuente), loLee);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Los_datos_de_Empresa_solo_son_propios_si_el_Centro_es_de_la_Empresa_del_Trabajador(bool centroDeOtraEmpresa, bool loLee) =>
        await ComprobarQuienLoLeeAsync(
            await GenerarAsync(CifDeOtro, FuenteDatoPlantilla.EmpresaRazonSocial, centroDeOtraEmpresa: centroDeOtraEmpresa), loLee);

    [Fact]
    public async Task Una_plantilla_atada_a_un_Centro_es_de_ese_Centro_aunque_solo_lleve_datos_del_Trabajador() =>
        await ComprobarQuienLoLeeAsync(await GenerarAsync(CifDeOtro, FuenteDatoPlantilla.TrabajadorPuesto, atadaAlCentro: true), false);

    [Fact]
    public async Task La_version_que_renueva_un_PDF_generado_sigue_siendo_para_el_mismo()
    {
        var generado = await GenerarAsync(CifDeOtro, FuenteDatoPlantilla.CentroNombre);
        Guid firmado;
        await using (var contexto = Contexto(_contratista.Id, _usuarioContratista))
        {
            var anterior = await contexto.Documentos.SingleAsync(d => d.Id == generado);
            var nuevo = anterior.NuevoDelMismoTitular(_hoy, VigenciaDocumento.NoCaduca, "y/firmado.pdf", null,
                AutorVersionDocumento.Persona(_usuarioContratista, _usuarioContratista));
            contexto.Documentos.Add(nuevo);
            anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
            firmado = nuevo.Id;
        }

        await ComprobarQuienLoLeeAsync(firmado, false);
    }

    /// <summary>
    /// Toda función que cita <c>Documentos</c> está en esta lista. Una nueva que devuelva originales a otro Tenant tiene que
    /// pasar por <c>app_inbound_documentos_del_contrato</c>, que es donde se filtra para quién son.
    /// </summary>
    [Fact]
    public async Task Las_funciones_que_leen_documentos_estan_declaradas()
    {
        string[] porElFiltro =
        [
            "app_inbound_apertura_sombra", "app_inbound_archivo_autorizado", "app_inbound_bloquear_fechas_documento",
            "app_inbound_documentos_autorizados", "app_inbound_documentos_autorizados_v2", "app_inbound_documentos_autorizados_v3",
            "app_inbound_documentos_para_indice",
            "app_inbound_enlazar_evidencia", "app_inbound_exigir_origen_evidencia",
            "fija_generacion_veredicto", "app_inbound_bloquear_trabajador_del_documento",
        ];
        string[] conMotivo =
        [
            "app_inbound_documentos_del_contrato", // El filtro.
            "app_documento_conserva_destinatario", // Disparador, dentro del Tenant propietario.
            "app_inbound_bloquear_certificado_aptitud", // Llama antes a bloquear_fechas_documento.
            "app_inbound_registrar_sombra", // Llama antes a bloquear_fechas_documento.
            "app_inbound_cierre_reserva_sombra", // Solo sistema: devuelve la fecha de un veredicto del propio Tenant TCE.
            "app_inbound_tec_veredictos_v3", // El Tenant TEC lee sus documentos.
            "app_inbound_tec_documentos_para_otro", // Los suyos que un contrato no recibe, con el mismo filtro.
            "app_inbound_enlazar_version", // Disparador: relaciona versiones y no devuelve ninguna.
            "app_inbound_documentos_del_alcance", // Sin llamadores ni permiso de ejecución.
        ];

        await using var contexto = Contexto(_lector.Id);
        var funciones = await contexto.Database.SqlQuery<LecturaDocumental>(
            $"""
             SELECT p.proname::text AS "Nombre",
                    CASE WHEN p.oid = 'public.registra_generacion_identidad()'::regprocedure
                          AND p.prorettype = 'trigger'::regtype
                          AND EXISTS (SELECT FROM pg_catalog.pg_trigger t
                                       WHERE t.tgfoid = p.oid AND t.tgrelid = 'public."Trabajadores"'::regclass
                                         AND t.tgname = 'TR_GeneracionIdentidad')
                         THEN p.prosrc END AS "CuerpoIdentidad",
                    CASE WHEN p.oid = 'public.app_inbound_tec_veredictos_v5()'::regprocedure
                         THEN p.prosrc END AS "CuerpoGenerales"
               FROM pg_catalog.pg_proc p WHERE strpos(p.prosrc, '"Documentos"') > 0
             """).ToListAsync();
        var disparador = funciones.Should().ContainSingle(f => f.CuerpoIdentidad != null).Which;
        SoloCompruebaVeredictoPendiente(disparador.CuerpoIdentidad!).Should().BeTrue(
            "el disparador solo puede comprobar el veredicto del Trabajador en el Tenant propietario");
        var generales = funciones.Should().ContainSingle(f => f.CuerpoGenerales != null).Which;
        SoloLeeDocumentosEn(generales.CuerpoGenerales!, ConsultaGeneralDelTenant).Should().BeTrue(
            "v5 solo puede comprobar el documento general del mismo Trabajador y Tenant propietario");
        funciones.Where(f => f.CuerpoIdentidad is null && f.CuerpoGenerales is null)
            .Select(f => f.Nombre).Should().BeEquivalentTo(porElFiltro.Concat(conMotivo));
        (await contexto.Database.SqlQuery<string>(
                $"""
                 SELECT p.proname::text AS "Value" FROM pg_catalog.pg_proc p
                  WHERE strpos(p.prosrc, 'app_inbound_documentos_del_contrato(') > 0
                 """).ToListAsync())
            .Should().Contain(porElFiltro);
    }

    private sealed record LecturaDocumental(string Nombre, string? CuerpoIdentidad, string? CuerpoGenerales);

    private const string ConsultaGeneralDelTenant = """
        CASE WHEN sal.aceptada OR e."Estado" <> 'Aceptada' OR NOT EXISTS (
            SELECT FROM public."Documentos" d WHERE d."TenantId" = v_tec AND d."Id" = e."DocumentoOrigenId"
              AND d."DestinatarioTenantTceId" IS NULL AND d."DestinatarioCentroTceId" IS NULL
              AND d."TrabajadorId" IS NOT DISTINCT FROM e."TrabajadorOrigenId"
        ) THEN '{}'::uuid[] ELSE ARRAY(
        """;

    private const string ConsultaVeredictoPendiente = """
        OR EXISTS (
            SELECT FROM public."VeredictosInbound" v
            JOIN public."Documentos" d ON d."TenantId"=v."TenantOrigenId" AND d."Id"=v."DocumentoOrigenId"
             WHERE v."TenantId"=c."TenantId" AND v."ContratoAccesoId"=c."Id"
               AND v."TenantOrigenId"=NEW."TenantId" AND d."TrabajadorId"=NEW."Id"
               AND v."Tipo"='Validado' AND v."Estado"='EnVentana')
        """;

    private static bool SoloCompruebaVeredictoPendiente(string cuerpo) =>
        SoloLeeDocumentosEn(cuerpo, ConsultaVeredictoPendiente);

    private static bool SoloLeeDocumentosEn(string cuerpo, string permitida)
    {
        static string SinSangria(string sql) =>
            string.Join('\n', sql.ReplaceLineEndings("\n").Split('\n').Select(linea => linea.TrimStart()));

        var sql = SinSangria(cuerpo);
        var consulta = SinSangria(permitida);
        var inicio = sql.IndexOf(consulta, StringComparison.Ordinal);
        return inicio >= 0 && !sql.Remove(inicio, consulta.Length).Contains("\"Documentos\"", StringComparison.Ordinal);
    }

    [Fact]
    public void El_detector_de_generales_rechaza_otro_Tenant_destinatarios_y_lecturas_adicionales()
    {
        const string sql = ConsultaGeneralDelTenant;
        SoloLeeDocumentosEn(sql, sql).Should().BeTrue();
        SoloLeeDocumentosEn(sql.Replace("NOT EXISTS (", "EXISTS (", StringComparison.Ordinal), sql).Should().BeFalse();
        foreach (var filtro in new[] { "sal.aceptada OR ", "e.\"Estado\" <> 'Aceptada' OR ",
                     "d.\"TenantId\" = v_tec AND ", " AND d.\"Id\" = e.\"DocumentoOrigenId\"", "d.\"DestinatarioTenantTceId\" IS NULL AND ",
                     "AND d.\"DestinatarioCentroTceId\" IS NULL", "AND d.\"TrabajadorId\" IS NOT DISTINCT FROM e.\"TrabajadorOrigenId\"" })
            SoloLeeDocumentosEn(sql.Replace(filtro, "", StringComparison.Ordinal), sql).Should().BeFalse();
        SoloLeeDocumentosEn(sql + "\nPERFORM 1 FROM public.\"Documentos\";", sql).Should().BeFalse();
    }

    [Fact]
    public void El_detector_exige_el_Tenant_propietario_y_descarta_otra_lectura_de_documentos()
    {
        SoloCompruebaVeredictoPendiente(ConsultaVeredictoPendiente).Should().BeTrue();
        SoloCompruebaVeredictoPendiente(ConsultaVeredictoPendiente.Replace(
            "v.\"TenantOrigenId\"=NEW.\"TenantId\" AND ", "", StringComparison.Ordinal)).Should().BeFalse();
        SoloCompruebaVeredictoPendiente(ConsultaVeredictoPendiente + "\nPERFORM 1 FROM public.\"Documentos\";").Should().BeFalse();
    }

    private async Task<Guid> GenerarAsync(
        string? cif, FuenteDatoPlantilla fuente, bool atadaAlCentro = false, bool centroDeOtraEmpresa = false)
    {
        await using var contexto = Contexto(_contratista.Id);
        var cliente = Empresa.CrearComoCliente("Cliente en la contratista", cif ?? CifDeOtro, false, null, null);
        if (cif is null) cliente.Actualizar(cliente.RazonSocial, null);
        contexto.Empresas.Add(cliente);
        var general = await contexto.Documentos.SingleAsync(d => d.Id == _deTrabajador);
        var suEmpresa = (await contexto.Trabajadores.SingleAsync(t => t.Id == general.TrabajadorId)).EmpresaId!.Value;
        var centro = new Centro(cliente.Id, centroDeOtraEmpresa ? cliente.Id : suEmpresa, "Centro en la contratista");
        contexto.Centros.Add(centro);
        var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Entrega", AmbitoAplicacion.Trabajador,
            FormatoOrigenPlantilla.PdfVisual, general.TipoDocumentoId, centroId: atadaAlCentro ? centro.Id : null);
        contexto.PlantillasDocumento.Add(plantilla);
        await contexto.SaveChangesAsync();
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "y/plantilla.pdf", new string('a', 64));
        version.EstablecerElementos([
            new(version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "DNI", FuenteDatoPlantilla.TrabajadorDni),
            new(version.Id, TipoElementoPlantilla.Texto, 1, 0, 20, 10, 10, "Dato", fuente,
                valorConstante: fuente == FuenteDatoPlantilla.Constante ? "Obra" : null),
            new(version.Id, TipoElementoPlantilla.Firma, 1, 0, 40, 10, 10, "Firma", rolFirmante: RolFirmantePlantilla.Trabajador)]);
        contexto.PlantillasDocumentoVersion.Add(version);
        var documento = Documento.DeTrabajador(general.TrabajadorId!.Value, general.TipoDocumentoId, _hoy,
            VigenciaDocumento.NoCaduca, "y/generado.pdf");
        contexto.Documentos.Add(documento);
        contexto.DocumentosGenerados.Add(new(version.Id, documento.Id, "{}", _usuarioContratista, DateTime.UtcNow,
            trabajadorId: general.TrabajadorId, empresaId: centro.EmpresaId, centroId: centro.Id));
        await contexto.SaveChangesAsync();
        return documento.Id;
    }

    private async Task ComprobarQuienLoLeeAsync(Guid documento, bool loLee)
    {
        await using (var delLector = Contexto(_lector.Id, _usuarioLector))
        {
            var lector = new LectorDocumentosInboundEnBase(delLector);
            (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId)
                .Should().BeEquivalentTo(loLee ? [_deEmpresa, _deTrabajador, documento] : new[] { _deEmpresa, _deTrabajador });
            (await lector.ArchivoAutorizadoAsync(_vigente.Id, documento) is not null).Should().Be(loLee, "tampoco por su identificador");
            (await delLector.Database.SqlQuery<int>(
                    $"""SELECT 1 AS "Value" FROM public.app_inbound_apertura_sombra({_vigente.Id}, {documento})""").AnyAsync())
                .Should().Be(loLee);
            // Quien no es la Empresa contratista del contrato no sabe nada de sus documentos.
            (await new LectorRequerimientosTecEnBase(delLector).DocumentosParaOtroAsync()).Should().BeEmpty();
        }

        await using var delContratista = Contexto(_contratista.Id, _usuarioContratista);
        (await new LectorRequerimientosTecEnBase(delContratista).DocumentosParaOtroAsync())
            .Where(d => d.ContratoAccesoId == _vigente.Id).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo(loLee ? [] : new[] { documento });
    }
}
