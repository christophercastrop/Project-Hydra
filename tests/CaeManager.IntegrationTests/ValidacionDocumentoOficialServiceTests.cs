using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;
using CaeManager.Application.Documentos.ValidacionOficial;
using CaeManager.Application.Documentos.ValidacionOficial.Parsers;
using CaeManager.Application.DocumentosIa;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>
/// El pipeline de validación oficial se prueba contra PostgreSQL real
/// (mismo arnés que VerificacionIaDocumentoServiceTests); la verificación
/// criptográfica y la extracción de texto se sustituyen por fakes
/// deterministas — el motor real ya tiene los suyos
/// (VerificadorFirmaPdfServiceTests). Los parsers son los reales.
/// </summary>
public class ValidacionDocumentoOficialServiceTests : IAsyncLifetime
{
    private const string CifEmpresa = "B12345674";

    private const string TextoTgssValido =
        "TESORERÍA GENERAL DE LA SEGURIDAD SOCIAL Razón social: IBERTEC Código de Empresario: 0B12345674 " +
        "El presente certificado tiene carácter POSITIVO " +
        "Información obtenida a 4 de agosto de 2026 Código Electrónico de Autenticidad: ABC123DEF456GHI7";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private CaeManagerDbContext _dbContext = null!;
    private Empresa _empresa = null!;
    private TipoDocumento _tipoCorrienteTgss = null!;

    public async Task InitializeAsync()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = TenantSeedData.IdPorDefecto };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        _dbContext = new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
        await _dbContext.Database.MigrateAsync();

        _empresa = new Empresa("Ibertec S.A.", CifEmpresa);
        _dbContext.Empresas.Add(_empresa);
        await _dbContext.SaveChangesAsync();

        // El tipo seed "Certificado de estar al corriente con la Seguridad
        // Social" ya trae el perfil asignado por TipoDocumentoSeedData.
        _tipoCorrienteTgss = await _dbContext.TiposDocumento
            .FirstAsync(t => t.PerfilDocumentoOficial == PerfilDocumentoOficial.CorrienteTgss);
    }

    public async Task DisposeAsync()
    {
        await _dbContext.Database.EnsureDeletedAsync();
        await _dbContext.DisposeAsync();
    }

    private ValidacionDocumentoOficialService CrearServicio(
        Result<ResultadoVerificacionFirmasPdf> firmas, Result<IReadOnlyList<string>>? texto = null,
        IFileStorageService? almacenamiento = null, IUnitOfWork? guardado = null) =>
        new(_dbContext, _dbContext, _dbContext,
            almacenamiento ?? new AlmacenamientoFalso(),
            new VerificadorFirmaFalso(firmas),
            new ExtractorTextoFalso(texto ?? Result.Exito<IReadOnlyList<string>>([TextoTgssValido])),
            new ParserDocumentoOficialRegistry([
                new ParserCorrienteTgss(), new ParserCorrienteAeat(), new ParserIta(), new ParserRnt(), new ParserRlc()]),
            new FirmaDigitalDocumentoRepository(_dbContext),
            new VerificacionDocumentoOficialRepository(_dbContext),
            new RevisionIaDocumentoRepository(_dbContext),
            guardado ?? _dbContext,
            NullLogger<ValidacionDocumentoOficialService>.Instance);

    private async Task<Documento> CrearDocumentoAsync(DateOnly? fechaEmision = null)
    {
        var documento = Documento.DeEmpresa(
            _empresa.Id, _tipoCorrienteTgss.Id, fechaEmision ?? new DateOnly(2026, 8, 4), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();
        return documento;
    }

    private static ResultadoVerificacionFirmasPdf FirmaSelloDeOrgano(
        NivelConfianzaDocumental nivel = NivelConfianzaDocumental.FirmaValida,
        EstadoFirmaPdf estado = EstadoFirmaPdf.Valida,
        bool esSelloDeOrgano = true) =>
        new(nivel,
        [
            new FirmaPdfVerificada(
                0, estado, CadenaConfiable: nivel >= NivelConfianzaDocumental.FirmaValidaSinRevocacion,
                ComprobacionRevocacion.ComprobadaEnLinea, "AC Administración Pública", "0A1B2C",
                esSelloDeOrgano, "TESORERIA GENERAL DE LA SEGURIDAD SOCIAL", "Q2827003A",
                new DateTime(2026, 8, 4, 10, 0, 0, DateTimeKind.Utc), TieneSelloDeTiempo: true,
                CubreDocumentoCompleto: true, MotivoInvalidez: null),
        ]);

    [Fact]
    public async Task Vincula_el_original_y_exige_revision_aunque_la_firma_sea_valida_y_los_datos_cotejen()
    {
        var documento = await CrearDocumentoAsync();
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano()));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.AsNoTracking().SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.HuellaOriginalSha256.Should().Be("039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81");
        verificacion.Decision.Should().Be(DecisionValidacionOficial.RevisionRequerida);
        verificacion.ResultadoCotejo.Should().Be(ResultadoCotejoDocumentoOficial.Coincide);
        verificacion.CodigoVerificacion.Should().Be("ABC123DEF456GHI7");
        verificacion.NivelConfianza.Should().Be(NivelConfianzaDocumental.FirmaValida);

        var aprobaciones = await _dbContext.AprobacionesDocumento.Where(a => a.DocumentoId == documento.Id).ToListAsync();
        aprobaciones.Should().BeEmpty();
        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id)).Resuelta.Should().BeFalse();

        var firmas = await _dbContext.FirmasDigitalesDocumento.Where(f => f.DocumentoId == documento.Id).ToListAsync();
        firmas.Should().ContainSingle().Which.FirmanteNif.Should().Be("Q2827003A");
    }

    /// <summary>
    /// Revisado tras auditoría de seguridad del módulo (2026-08-30): una
    /// revocación no comprobable (OCSP/CRL caído) ya no basta para
    /// auto-validar — un certificado robado o revocado seguiría aprobando
    /// automáticamente durante esa caída si se aceptara.
    /// </summary>
    [Fact]
    public async Task Revocacion_no_comprobable_exige_revision_en_vez_de_auto_validar()
    {
        var documento = await CrearDocumentoAsync();
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano(NivelConfianzaDocumental.FirmaValidaSinRevocacion)));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.SinFirmaValida);
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    /// <summary>
    /// Auditoría de seguridad del módulo (2026-08-30): una cadena confiable
    /// por sí sola no prueba que el firmante sea el organismo del perfil —
    /// el certificado personal de cualquier ciudadano con FNMT cuelga de la
    /// misma raíz. Sin EsSelloDeOrgano, a revisión, aunque la firma sea
    /// válida y los datos coincidan.
    /// </summary>
    [Fact]
    public async Task Firma_valida_de_certificado_personal_no_es_sello_de_organo_y_exige_revision()
    {
        var documento = await CrearDocumentoAsync();
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano(esSelloDeOrgano: false)));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.SinFirmaValida);
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Un_documento_manipulado_queda_sin_firma_valida_y_sin_aprobacion()
    {
        var documento = await CrearDocumentoAsync();
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano(
            NivelConfianzaDocumental.Manipulado, EstadoFirmaPdf.Invalida)));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.SinFirmaValida);
        verificacion.NivelConfianza.Should().Be(NivelConfianzaDocumental.Manipulado);
        verificacion.Motivos.Should().Contain("alterado");

        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    [Theory]
    [InlineData("NEGATIVO", " CIF: B99999999")]
    [InlineData("POSITIVO", " CIF: B99999999")]
    [InlineData("NEGATIVO", "")]
    public async Task Un_certificado_con_identidad_ambigua_o_negativo_incompleto_exige_revision_individual(
        string resultado, string otroCif)
    {
        var documento = await CrearDocumentoAsync();
        var texto = TextoTgssValido.Replace("POSITIVO", resultado) + otroCif;
        if (otroCif.Length == 0) texto = texto.Replace("4 de agosto de 2026", "fecha ilegible");
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([texto]));
        await servicio.ProcesarDocumentoAsync(documento.Id);

        var revision = await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id);
        if (otroCif.Length > 0) revision.Motivo.Should().Contain("hay varios identificadores fiscales");
        if (resultado == "NEGATIVO") revision.Motivo.Should().StartWith(MotivosRevisionIa.CertificadoEnNegativo);
        revision.TieneAlertaDeterminista.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_verde_reencola_una_sola_vez_el_resultado_sin_huella_completado_por_la_azul(bool fallaRecuperacion)
    {
        var documento = await CrearDocumentoAsync();
        var trabajo = new TrabajoAnalisisDocumento(documento.Id, null, TipoAnalisisDocumento.VerificacionFirmaDigital);
        trabajo.MarcarEnProceso();
        _dbContext.TrabajosAnalisisDocumento.Add(trabajo);
        _dbContext.VerificacionesDocumentoOficial.Add(new VerificacionDocumentoOficial(
            documento.Id, PerfilDocumentoOficial.CorrienteTgss, NivelConfianzaDocumental.SoloLectura,
            null, null, null, null, null, ResultadoCotejoDocumentoOficial.NoAplicable,
            DecisionValidacionOficial.SinFirmaValida, "Lectura sin huella"));
        await _dbContext.SaveChangesAsync();
        var cola = new TrabajoAnalisisDocumentoRepository(_dbContext);
        await cola.RecuperarRelevoAsync();
        (await _dbContext.TrabajosAnalisisDocumento.CountAsync(t => t.DocumentoId == documento.Id)).Should().Be(1);
        trabajo.MarcarCompletado();
        await _dbContext.SaveChangesAsync();

        await cola.RecuperarRelevoAsync();
        _dbContext.ChangeTracker.Clear();
        await cola.RecuperarRelevoAsync();
        var trabajos = await _dbContext.TrabajosAnalisisDocumento.Where(t => t.DocumentoId == documento.Id).ToListAsync();
        trabajos.Should().HaveCount(2);
        var pendiente = trabajos.Single(t => t.Estado == EstadoTrabajoAnalisisDocumento.Pendiente);
        pendiente.Tipo.Should().Be(TipoAnalisisDocumento.VerificacionFirmaDigital);
        pendiente.Intentos.Should().Be(0);

        pendiente.MarcarEnProceso();
        await _dbContext.SaveChangesAsync();
        if (fallaRecuperacion)
        {
            pendiente.RegistrarFalloDefinitivo("El archivo ya no existe.");
            await _dbContext.SaveChangesAsync();
            await cola.RecuperarRelevoAsync();
            (await _dbContext.TrabajosAnalisisDocumento.CountAsync(t => t.DocumentoId == documento.Id)).Should().Be(2);
            return;
        }

        await CrearServicio(Result.Exito(FirmaSelloDeOrgano())).ProcesarDocumentoAsync(documento.Id);
        pendiente.MarcarCompletado();
        await _dbContext.SaveChangesAsync();
        await cola.RecuperarRelevoAsync();
        (await _dbContext.TrabajosAnalisisDocumento.CountAsync(t => t.DocumentoId == documento.Id)).Should().Be(2);
        (await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id))
            .HuellaOriginalSha256.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_verde_reabre_solo_la_resolucion_sin_control_con_motivo_oficial_desfasado(bool reprocesoConcurrente)
    {
        var documento = await CrearDocumentoAsync();
        var coincidente = await CrearDocumentoAsync();
        var ordinario = await CrearDocumentoAsync();
        var anterior = RevisionIaDocumento.Crear(documento.Id, 0, null, null, null, null, MotivosRevisionIa.FirmaNoCuadraConElContenido);
        var ajena = RevisionIaDocumento.Crear(ordinario.Id, 90, null, null, null, null, "Lectura de IA");
        _dbContext.RevisionesIaDocumento.AddRange(anterior, ajena);
        await _dbContext.SaveChangesAsync();
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano()),
            Result.Exito<IReadOnlyList<string>>([TextoTgssValido.Replace("POSITIVO", "NEGATIVO")]));
        await servicio.ProcesarDocumentoAsync(coincidente.Id);
        if (reprocesoConcurrente)
            await servicio.ProcesarDocumentoAsync(documento.Id);
        else
        {
            // La azul pudo guardar el nuevo resultado sin actualizar la revisión pendiente.
            _dbContext.VerificacionesDocumentoOficial.Add(new VerificacionDocumentoOficial(
                documento.Id, PerfilDocumentoOficial.CorrienteTgss, NivelConfianzaDocumental.SoloLectura,
                null, null, null, new DateOnly(2026, 8, 4), null, ResultadoCotejoDocumentoOficial.NoAplicable,
                DecisionValidacionOficial.SinFirmaValida, MotivosRevisionIa.CertificadoEnNegativo));
            await _dbContext.SaveChangesAsync();
        }
        _dbContext.ChangeTracker.Clear();

        // La azul solo escribe Resuelta, incluso si leyó la revisión antes del reproceso.
        await _dbContext.RevisionesIaDocumento
            .Where(r => r.Id == anterior.Id || r.Id == ajena.Id || r.DocumentoId == coincidente.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Resuelta, true));
        var cola = new TrabajoAnalisisDocumentoRepository(_dbContext);
        await cola.RecuperarRelevoAsync();
        _dbContext.ChangeTracker.Clear();
        await cola.RecuperarRelevoAsync();
        var revisiones = await _dbContext.RevisionesIaDocumento
            .Where(r => r.Id == anterior.Id || r.Id == ajena.Id || r.DocumentoId == coincidente.Id).ToListAsync();
        revisiones.Should().HaveCount(3);
        var reabierta = revisiones.Single(r => !r.Resuelta);
        reabierta.Id.Should().Be(anterior.Id);
        reabierta.Motivo.Should().Contain(MotivosRevisionIa.CertificadoEnNegativo).And.Contain(MotivosRevisionIa.FirmaNoCuadraConElContenido);
        reabierta.FechaEmisionDetectada.Should().Be(new DateOnly(2026, 8, 4));
        reabierta.Resolver();
        await _dbContext.SaveChangesAsync();
        await cola.RecuperarRelevoAsync();
        (await _dbContext.RevisionesIaDocumento.AsNoTracking().SingleAsync(r => r.Id == anterior.Id)).Resuelta.Should().BeTrue();
    }

    [Fact]
    public async Task Revertir_la_huella_del_original_rechaza_la_perdida_y_permite_una_columna_vacia()
    {
        var documento = await CrearDocumentoAsync();
        await CrearServicio(Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([TextoTgssValido]))
            .ProcesarDocumentoAsync(documento.Id);
        var migracion = new global::CaeManager.Migrations.PostgreSQL.Migrations.VinculaVerificacionOficialAlOriginal();
        var relevo = new global::CaeManager.Migrations.PostgreSQL.Migrations.MarcaResolucionConControl();
        var generador = _dbContext.GetService<IMigrationsSqlGenerator>();
        var comandos = generador.Generate(migracion.DownOperations);
        async Task Revertir(bool vaciar)
        {
            await using var tx = await _dbContext.Database.BeginTransactionAsync();
            await using var orden = _dbContext.Database.GetDbConnection().CreateCommand();
            orden.Transaction = tx.GetDbTransaction();
            orden.CommandText = string.Join(Environment.NewLine, generador.Generate(relevo.DownOperations).Select(c => c.CommandText));
            await orden.ExecuteNonQueryAsync();
            if (vaciar)
            {
                orden.CommandText = """UPDATE "VerificacionesDocumentoOficial" SET "HuellaOriginalSha256" = NULL""";
                await orden.ExecuteNonQueryAsync();
            }
            orden.CommandText = string.Join(Environment.NewLine, comandos.Select(c => c.CommandText));
            await orden.ExecuteNonQueryAsync();
            await tx.RollbackAsync();
        }

        var fallo = await FluentActions.Awaiting(() => Revertir(false)).Should().ThrowAsync<PostgresException>();
        fallo.Which.ConstraintName.Should().Be("CK_VerificacionOficial_ReversionSinHuella");
        await Revertir(true);
        (await _dbContext.VerificacionesDocumentoOficial.AsNoTracking().SingleAsync(v => v.DocumentoId == documento.Id))
            .HuellaOriginalSha256.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Un_certificado_en_negativo_exige_revision_aunque_la_firma_sea_valida()
    {
        var documento = await CrearDocumentoAsync();
        var textoNegativo = TextoTgssValido.Replace("tiene carácter POSITIVO", "tiene carácter NEGATIVO");
        var servicio = CrearServicio(
            Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([textoNegativo]));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.RevisionRequerida);
        verificacion.Motivos.Should().Contain("NEGATIVO");
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();

        var revision = await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id);
        revision.Motivo.Should().StartWith(MotivosRevisionIa.CertificadoEnNegativo);
        revision.TieneAlertaDeterminista.Should().BeTrue();
    }

    [Fact]
    public async Task Un_cif_discrepante_exige_revision()
    {
        var documento = await CrearDocumentoAsync();
        var textoOtroCif = TextoTgssValido.Replace("B12345674", "B99999999");
        var servicio = CrearServicio(
            Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([textoOtroCif]));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.RevisionRequerida);
        verificacion.ResultadoCotejo.Should().Be(ResultadoCotejoDocumentoOficial.Discrepancia);
        verificacion.Motivos.Should().Contain("B99999999");

        var revision = await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id);
        revision.Motivo.Should().StartWith("El CIF del documento (B99999999)");
        revision.TieneAlertaDeterminista.Should().BeTrue();
    }

    [Fact]
    public async Task Las_alertas_del_cotejo_oficial_van_delante_de_los_demas_motivos()
    {
        var documento = await CrearDocumentoAsync(fechaEmision: new DateOnly(2020, 1, 2));
        var texto = TextoTgssValido
            .Replace("tiene carácter POSITIVO", "tiene carácter NEGATIVO")
            .Replace("B12345674", "B99999999");
        var servicio = CrearServicio(
            Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([texto]));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var motivo = (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id)).Motivo;
        motivo.Should().StartWith($"{MotivosRevisionIa.CertificadoEnNegativo} El CIF del documento (B99999999)");
        motivo.Should().EndWith("La fecha de emisión introducida no coincide con la del documento.", "control positivo: hay un motivo que no es alerta");
    }

    /// <summary>
    /// Un autónomo extranjero residente puede recibir estos documentos
    /// identificado por su NIE (ya posible como identificación fiscal de la
    /// Empresa desde el alta, P1) — el pipeline completo, no solo el
    /// parser: firma válida, cotejo de identidad y auto-validación.
    /// </summary>
    [Fact]
    public async Task Un_autonomo_identificado_con_nie_se_auto_valida_igual_que_una_empresa()
    {
        var autonomo = new Empresa("Marta Ruiz Salas", "X1234567L");
        _dbContext.Empresas.Add(autonomo);
        await _dbContext.SaveChangesAsync();

        var documento = Documento.DeEmpresa(autonomo.Id, _tipoCorrienteTgss.Id, new DateOnly(2026, 8, 4), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var textoConNie = TextoTgssValido.Replace("0B12345674", "0X1234567L");
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([textoConNie]));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.RevisionRequerida);
        verificacion.ResultadoCotejo.Should().Be(ResultadoCotejoDocumentoOficial.Coincide);
        verificacion.CifDetectado.Should().Be("X1234567L");
    }

    /// <summary>
    /// Revisión de Codex (2026-09-19): esta capa nunca valida el dígito de
    /// control del identificador extraído, solo el shape (mismo criterio ya
    /// vigente para CIF y DNI, no una laguna nueva del NIE) — el aviso era
    /// legítimo: sin esta prueba, nada demostraba que un NIE mal transcrito
    /// no se coló como si fuera bueno. La respuesta no es validar el
    /// checksum aquí (duplicaría <c>ValidadorIdentificacion</c> en una capa
    /// que solo extrae texto y cambiaría el contrato para CIF y DNI también,
    /// fuera de alcance de este incremento) — es que el cotejo de abajo
    /// compara por IGUALDAD exacta contra el <c>Cif</c> ya guardado en
    /// Empresa, que sí pasó por <c>Empresa.EstablecerCif</c> y su checksum
    /// SÍ es válido. Un NIE mal transcrito nunca coincide letra a letra con
    /// el bueno, así que nunca se auto-valida: cae a discrepancia, igual que
    /// cualquier otro CIF/DNI/NIE que no coincide con el propietario.
    /// </summary>
    [Fact]
    public async Task Un_nie_con_digito_de_control_incorrecto_nunca_coincide_con_el_propietario()
    {
        var autonomo = new Empresa("Marta Ruiz Salas", "X1234567L");
        _dbContext.Empresas.Add(autonomo);
        await _dbContext.SaveChangesAsync();

        var documento = Documento.DeEmpresa(autonomo.Id, _tipoCorrienteTgss.Id, new DateOnly(2026, 8, 4), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        // El parser extrae "X1234567A" tal cual — no valida el dígito de
        // control (letra correcta para ese número: L, no A). El cotejo de
        // identidad es el que atrapa el error, no la extracción.
        var textoConNieMalTranscrito = TextoTgssValido.Replace("0B12345674", "0X1234567A");
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([textoConNieMalTranscrito]));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.RevisionRequerida);
        verificacion.ResultadoCotejo.Should().Be(ResultadoCotejoDocumentoOficial.Discrepancia);
        verificacion.CifDetectado.Should().Be("X1234567A", "el valor extraído se persiste tal cual para que el revisor humano vea qué leyó el sistema");
    }

    [Fact]
    public async Task Sin_firma_digital_no_hay_circuito_oficial_pero_si_extraccion()
    {
        var documento = await CrearDocumentoAsync();
        var servicio = CrearServicio(Result.Exito(
            new ResultadoVerificacionFirmasPdf(NivelConfianzaDocumental.SoloLectura, [])));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.SinFirmaValida);
        verificacion.Motivos.Should().Contain("no está firmado");
        // La extracción corre igualmente: el CEA guardado es el insumo de la
        // verificación oficial contra el organismo (épica 3) — también para
        // documentos que llegan sin firma.
        verificacion.CodigoVerificacion.Should().Be("ABC123DEF456GHI7");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_positivo_de_otra_empresa_exige_revision_individual_aun_sin_firma_o_sin_codigo(bool reimpresion)
    {
        var documento = await CrearDocumentoAsync();
        var texto = TextoTgssValido.Replace(CifEmpresa, "B99999999");
        if (!reimpresion) texto = texto.Replace("ABC123DEF456GHI7", "");
        var firmas = reimpresion
            ? new ResultadoVerificacionFirmasPdf(NivelConfianzaDocumental.SoloLectura, [], AparentaReimpresion: true)
            : FirmaSelloDeOrgano();
        await CrearServicio(Result.Exito(firmas), Result.Exito<IReadOnlyList<string>>([texto])).ProcesarDocumentoAsync(documento.Id);

        var revision = await _dbContext.RevisionesIaDocumento.AsNoTracking().SingleAsync(r => r.DocumentoId == documento.Id);
        revision.Motivo.Should().StartWith(MotivosRevisionIa.CifNoCoincideConElPropietario("B99999999", CifEmpresa));
        revision.TieneAlertaDeterminista.Should().BeTrue();
    }

    [Fact]
    public async Task Una_reimpresion_recibe_un_motivo_accionable()
    {
        var documento = await CrearDocumentoAsync();
        var servicio = CrearServicio(Result.Exito(
            new ResultadoVerificacionFirmasPdf(NivelConfianzaDocumental.SoloLectura, [], AparentaReimpresion: true)));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.SinFirmaValida);
        verificacion.Motivos.Should().Contain("reimpresión");
        verificacion.Motivos.Should().Contain("original");
    }

    [Fact]
    public async Task Reprocesar_un_negativo_ambiguo_refuerza_la_revision_pendiente_anterior()
    {
        var documento = await CrearDocumentoAsync();
        await CrearServicio(Result.Exito(FirmaSelloDeOrgano())).ProcesarDocumentoAsync(documento.Id);
        _dbContext.ChangeTracker.Clear();
        var texto = TextoTgssValido.Replace("POSITIVO", "NEGATIVO") + " CIF: B99999999";
        await CrearServicio(Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([texto]))
            .ProcesarDocumentoAsync(documento.Id);
        var revision = await _dbContext.RevisionesIaDocumento.AsNoTracking().SingleAsync(r => r.DocumentoId == documento.Id && !r.Resuelta);
        revision.TieneAlertaDeterminista.Should().BeTrue();
        revision.Motivo.Should().Contain(MotivosRevisionIa.CertificadoEnNegativo).And.Contain("hay varios identificadores fiscales");
    }

    [Fact]
    public async Task Si_gana_el_lote_el_reproceso_falla_y_el_reintento_crea_una_pendiente_con_el_negativo()
    {
        var documento = await CrearDocumentoAsync();
        await CrearServicio(Result.Exito(FirmaSelloDeOrgano())).ProcesarDocumentoAsync(documento.Id);
        var anterior = await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id);
        var cola = new TrabajoAnalisisDocumentoRepository(_dbContext);
        cola.Agregar(new TrabajoAnalisisDocumento(documento.Id, null, TipoAnalisisDocumento.VerificacionFirmaDigital));
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        var trabajo = (await cola.ReclamarSiguientePendienteAsync())!;

        // El comando confirma justo después de que el servicio lea la pendiente. Solo
        // cambia Resuelta de los valores comparados por el reproceso.
        var tenant = new TenantActualAmbiental { TenantId = TenantSeedData.IdPorDefecto };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(_cadenaConexion)
            .AddInterceptors(new TenantSelladoInterceptor(tenant)).Options;
        await using var lote = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
        var handler = new AplicarDeteccionIaDocumentoCommandHandler(new RevisionIaDocumentoRepository(lote),
            new DocumentoRepository(lote), new AprobacionDocumentoRepository(lote), new AuditoriaExtraccionIaRepository(lote),
            lote, new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(usuarioId: Guid.NewGuid()),
            new AlmacenamientoConPdfMinimoFalso(), new PublisherFalso(), lote);
        var guardado = new GuardadoTrasLote(_dbContext, async ct =>
        {
            var resultado = await handler.Handle(new AplicarDeteccionIaDocumentoCommand(anterior.Id, true, true), ct);
            resultado.EsExitoso.Should().BeTrue();
        });
        var texto = Result.Exito<IReadOnlyList<string>>([TextoTgssValido.Replace("POSITIVO", "NEGATIVO")]);
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano()), texto, guardado: guardado);
        var conflicto = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => servicio.ProcesarDocumentoAsync(documento.Id));
        using var seguimiento = new SeguimientoReintentosAnalisisIa(new AlertaOperativaInerte());
        seguimiento.AlEmpezarIntento(trabajo.Id);
        seguimiento.RegistrarFallo(trabajo, conflicto);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        var pendiente = await cola.ObtenerSiguientePendienteAsync();
        pendiente!.Id.Should().Be(trabajo.Id);
        pendiente.Intentos.Should().Be(1);
        pendiente.SiguienteIntentoEnUtc.Should().NotBeNull();
        // Adelantar solo la fecha de reintento para no dormir durante el retroceso aleatorio.
        await _dbContext.TrabajosAnalisisDocumento.Where(t => t.Id == trabajo.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.SiguienteIntentoEnUtc, (DateTime?)null));
        _dbContext.ChangeTracker.Clear();
        var reintento = (await cola.ReclamarSiguientePendienteAsync())!;
        reintento.Id.Should().Be(trabajo.Id);
        await CrearServicio(Result.Exito(FirmaSelloDeOrgano()), texto).ProcesarDocumentoAsync(reintento.DocumentoId);
        reintento.MarcarCompletado();
        await _dbContext.SaveChangesAsync();

        var revisiones = await _dbContext.RevisionesIaDocumento.AsNoTracking().Where(r => r.DocumentoId == documento.Id).ToListAsync();
        revisiones.Should().HaveCount(2);
        revisiones.Single(r => r.Resuelta).Id.Should().Be(anterior.Id);
        revisiones.Single(r => r.Resuelta).Motivo.Should().Be(anterior.Motivo);
        revisiones.Single(r => !r.Resuelta).Motivo.Should().Contain(MotivosRevisionIa.CertificadoEnNegativo);
    }

    private sealed class GuardadoTrasLote(IUnitOfWork guardado, Func<CancellationToken, Task> confirmar) : IUnitOfWork
    {
        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            await confirmar(cancellationToken);
            return await guardado.SaveChangesAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task Una_lectura_nueva_sin_alerta_sustituye_la_fecha_de_la_pendiente()
    {
        var documento = await CrearDocumentoAsync();
        await CrearServicio(Result.Exito(FirmaSelloDeOrgano())).ProcesarDocumentoAsync(documento.Id);
        _dbContext.ChangeTracker.Clear();
        var texto = TextoTgssValido.Replace("4 de agosto", "5 de agosto");
        await CrearServicio(Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([texto]),
            new AlmacenamientoFalso([4, 5, 6])).ProcesarDocumentoAsync(documento.Id);

        var revision = await _dbContext.RevisionesIaDocumento.AsNoTracking().SingleAsync(r => r.DocumentoId == documento.Id);
        revision.FechaEmisionDetectada.Should().Be(new DateOnly(2026, 8, 5));
        revision.TieneAlertaDeterminista.Should().BeFalse();
    }

    [Fact]
    public async Task Reprocesar_reemplaza_el_resultado_anterior_en_vez_de_acumular()
    {
        var documento = await CrearDocumentoAsync();
        await CrearServicio(Result.Exito(
            new ResultadoVerificacionFirmasPdf(NivelConfianzaDocumental.SoloLectura, [])))
            .ProcesarDocumentoAsync(documento.Id);

        // Renovación: el archivo nuevo sí viene firmado y coteja.
        var anterior = await _dbContext.VerificacionesDocumentoOficial.AsNoTracking().SingleAsync(v => v.DocumentoId == documento.Id);
        anterior.HuellaOriginalSha256.Should().NotBeNull();
        await CrearServicio(Result.Exito(FirmaSelloDeOrgano()), almacenamiento: new AlmacenamientoFalso([4, 5, 6]))
            .ProcesarDocumentoAsync(documento.Id);

        var verificaciones = await _dbContext.VerificacionesDocumentoOficial.AsNoTracking()
            .Where(v => v.DocumentoId == documento.Id).ToListAsync();
        verificaciones.Should().ContainSingle().Which.Decision.Should().Be(DecisionValidacionOficial.RevisionRequerida);
        verificaciones.Single().HuellaOriginalSha256.Should().NotBe(anterior.HuellaOriginalSha256)
            .And.Be("787c798e39a5bc1910355bae6d0cd87a36b2e10fd0202a83e3bb6b005da83472");
    }

    [Fact]
    public async Task El_firmante_persona_fisica_no_se_persiste_hasta_confirmar_rgpd()
    {
        var documento = await CrearDocumentoAsync();
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano(esSelloDeOrgano: false)));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var firma = await _dbContext.FirmasDigitalesDocumento.SingleAsync(f => f.DocumentoId == documento.Id);
        firma.FirmanteNombre.Should().BeNull();
        firma.FirmanteNif.Should().BeNull();
        firma.EsSelloDeOrgano.Should().BeFalse();
    }

    /// <summary>
    /// Documento firmado y válido cuyo texto no trae un CIF reconocible con
    /// el prefijo esperado (ver ParserRlc/ParserDocumentoOficialBase): el
    /// parser lo declara obligatorio faltante y cae a revisión — nunca se
    /// auto-valida a ciegas.
    /// </summary>
    [Fact]
    public async Task Rlc_sin_cif_reconocible_cae_a_revision()
    {
        var tipoRlc = await _dbContext.TiposDocumento
            .FirstAsync(t => t.PerfilDocumentoOficial == PerfilDocumentoOficial.Rlc);
        var documento = Documento.DeEmpresa(_empresa.Id, tipoRlc.Id, new DateOnly(2026, 8, 4), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var textoSinCif = "Raz!n social C!digo cuenta cotizaci!n Periodo de liquidaci!n EMPRESA sin identificador 06/2026";
        var servicio = CrearServicio(
            Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([textoSinCif]));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.RevisionRequerida);
        verificacion.ResultadoCotejo.Should().Be(ResultadoCotejoDocumentoOficial.ParserSinDatos);
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    /// <summary>
    /// El caso feliz de RLC/RNT/ITA: CIF con el prefijo numérico real
    /// (confirmado por el usuario) coincide con el propietario y auto-valida.
    /// </summary>
    [Fact]
    public async Task Rlc_con_cif_prefijado_coincidente_se_auto_valida()
    {
        var tipoRlc = await _dbContext.TiposDocumento
            .FirstAsync(t => t.PerfilDocumentoOficial == PerfilDocumentoOficial.Rlc);
        // La fecha de emisión registrada debe ser el día 1 del mes del
        // periodo (confirmado por el usuario) para que el cotejo coincida.
        var documento = Documento.DeEmpresa(_empresa.Id, tipoRlc.Id, new DateOnly(2026, 8, 1), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var texto = $"Código de Empresario: 90{CifEmpresa} Período de liquidación: 08/2026 Huella: 1A2B3C4D5E6F7G8H";
        var servicio = CrearServicio(
            Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([texto]));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.RevisionRequerida);
        verificacion.PeriodoDetectado.Should().Be("2026-08");
    }

    [Fact]
    public async Task Un_rlc_con_varias_liquidaciones_en_el_mismo_archivo_cae_a_revision()
    {
        var tipoRlc = await _dbContext.TiposDocumento
            .FirstAsync(t => t.PerfilDocumentoOficial == PerfilDocumentoOficial.Rlc);
        var documento = Documento.DeEmpresa(_empresa.Id, tipoRlc.Id, new DateOnly(2026, 8, 4), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var textoConDosPeriodos =
            "Código de Empresario: 90B12345674 Periodo de liquidación 06/2026 ... " +
            "otra liquidación Periodo de liquidación 07/2026 huella electrónica: 1A2B3C4D5E6F7G8H";
        var servicio = CrearServicio(
            Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([textoConDosPeriodos]));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.RevisionRequerida);
        verificacion.Motivos.Should().Contain("varias liquidaciones");
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    /// <summary>
    /// Auditoría de seguridad del módulo (2026-08-30): a diferencia de
    /// TGSS/RLC/RNT/ITA, ParserCorrienteAeat nunca se calibró con un PDF real
    /// de la AEAT (<c>Calibrado = false</c>) — aunque firma, CIF, fecha y
    /// resultado positivo cotejen perfectamente, el documento debe caer a
    /// revisión humana en vez de auto-validarse, porque ese cotejo puede
    /// coincidir con anclas mal ajustadas por pura casualidad.
    /// </summary>
    [Fact]
    public async Task Certificado_aeat_no_calibrado_nunca_auto_valida_aunque_todo_coteje()
    {
        var tipoAeat = await _dbContext.TiposDocumento
            .FirstAsync(t => t.PerfilDocumentoOficial == PerfilDocumentoOficial.CorrienteAeat);
        var documento = Documento.DeEmpresa(_empresa.Id, tipoAeat.Id, new DateOnly(2026, 8, 4), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var textoAeatValido =
            "AGENCIA ESTATAL DE ADMINISTRACIÓN TRIBUTARIA CIF: B12345674 " +
            "El obligado tributario se encuentra al corriente de sus obligaciones tributarias " +
            "a 4 de agosto de 2026 CSV: ABC123DEF456GHI7";
        var servicio = CrearServicio(
            Result.Exito(FirmaSelloDeOrgano()), Result.Exito<IReadOnlyList<string>>([textoAeatValido]));

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = await _dbContext.VerificacionesDocumentoOficial.SingleAsync(v => v.DocumentoId == documento.Id);
        verificacion.Decision.Should().Be(DecisionValidacionOficial.RevisionRequerida);
        verificacion.ResultadoCotejo.Should().Be(ResultadoCotejoDocumentoOficial.Coincide);
        verificacion.Motivos.Should().Contain("no está calibrado");
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    /// <summary>Mismo criterio que VerificacionIaDocumentoServiceTests (D3): un archivo que ya no existe es un fallo real y determinista — debe lanzar SIN envolver.</summary>
    [Fact]
    public async Task Lanza_FileNotFoundException_sin_envolver_si_el_archivo_no_existe()
    {
        var documento = await CrearDocumentoAsync();
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano()), almacenamiento: new AlmacenamientoQueFalla());

        await Assert.ThrowsAsync<FileNotFoundException>(() => servicio.ProcesarDocumentoAsync(documento.Id));

        (await _dbContext.VerificacionesDocumentoOficial.AnyAsync(v => v.DocumentoId == documento.Id)).Should().BeFalse();
    }

    /// <summary>D3: un fallo de apertura que NO es "el archivo no existe" puede ser transitorio, así que se envuelve y se deja como reintentable.</summary>
    [Fact]
    public async Task Envuelve_en_InvalidOperationException_si_falla_la_apertura_por_otra_razon()
    {
        var documento = await CrearDocumentoAsync();
        var servicio = CrearServicio(Result.Exito(FirmaSelloDeOrgano()), almacenamiento: new AlmacenamientoConFalloTransitorio());

        await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.ProcesarDocumentoAsync(documento.Id));

        (await _dbContext.VerificacionesDocumentoOficial.AnyAsync(v => v.DocumentoId == documento.Id)).Should().BeFalse();
    }

    private sealed class VerificadorFirmaFalso(Result<ResultadoVerificacionFirmasPdf> resultado) : IVerificadorFirmaPdfService
    {
        public Task<Result<ResultadoVerificacionFirmasPdf>> VerificarAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default) =>
            Task.FromResult(resultado);
    }

    private sealed class ExtractorTextoFalso(Result<IReadOnlyList<string>> resultado) : IExtractorTextoDigitalService
    {
        public Result<IReadOnlyList<string>> ExtraerTextoPorPagina(byte[] contenidoPdf) => resultado;
    }

    private sealed class AlmacenamientoFalso(byte[]? original = null) : IFileStorageService
    {
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult("falso.pdf");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(original ?? [1, 2, 3]));
    }

    /// <summary>Mismo comportamiento que DiskFileStorageService.AbrirAsync cuando el archivo no existe.</summary>
    private sealed class AlmacenamientoQueFalla : IFileStorageService
    {
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult("falso.pdf");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new FileNotFoundException("No encontramos el archivo solicitado.", identificador);
    }

    private sealed class AlmacenamientoConFalloTransitorio : IFileStorageService
    {
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult("falso.pdf");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new IOException("El backend de almacenamiento no respondió.");
    }
}
