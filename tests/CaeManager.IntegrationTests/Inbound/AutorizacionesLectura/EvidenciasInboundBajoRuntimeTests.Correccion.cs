using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>Corrección de una conclusión de aptitud bajo <c>cae_app_runtime</c>: qué niega la base y quién sigue bloqueado.</summary>
public partial class EvidenciasInboundBajoRuntimeTests
{
    private const string NoProcede = "TR_EvidenciasInbound_Correccion";

    [Fact]
    public async Task La_base_solo_admite_corregir_una_conclusion_Rechazada_del_mismo_contrato_tipo_y_Trabajador()
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        var noApto = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true);
        var aceptada = await ConclusionAsync(ConclusionAptitud.Apto, rechazada: false);
        var deOtraPersona = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true, trabajador: Guid.NewGuid());
        var formacion = await RegistrarAsync(_formacion, _tipoFormacionX);

        (await ErrorAlInsertarAsync(aceptada)).Should().Be((PostgresErrorCodes.CheckViolation, NoProcede), "sigue Aceptada");
        (await ErrorAlInsertarAsync(deOtraPersona)).Should().Be((PostgresErrorCodes.CheckViolation, NoProcede), "es de otra persona");
        (await ErrorAlInsertarAsync(Guid.NewGuid())).Should().Be((PostgresErrorCodes.CheckViolation, NoProcede), "no existe");
        (await ErrorBajoRuntimeAsync($"UPDATE \"EvidenciasInbound\" SET \"Estado\" = 'Rechazada' WHERE \"Id\" = '{formacion}'")).Should().BeNull();
        (await ErrorAlInsertarAsync(formacion, tipo: _tipoFormacionX)).Should().Be((PostgresErrorCodes.CheckViolation, NoProcede), "no es un certificado de aptitud");
        (await ErrorAlInsertarAsync(noApto, contrato: Guid.NewGuid())).Should().Be((PostgresErrorCodes.CheckViolation, NoProcede), "es de otro contrato");
        (await ErrorAlInsertarAsync(noApto, tenantOrigen: Guid.NewGuid())).Should().Be((PostgresErrorCodes.CheckViolation, NoProcede), "es de otro Tenant TEC");
        (await ErrorAlInsertarAsync(noApto, tipo: _tipoFormacionX)).Should().Be((PostgresErrorCodes.CheckViolation, NoProcede), "es de otro tipo");

        var correccion = await ConclusionAsync(ConclusionAptitud.Apto, rechazada: false, corrige: noApto);
        // Desde otro original: con el mismo chocaría también la clave del original.
        (await ErrorAlInsertarAsync(noApto, documento: await OtroOriginalAsync())).Should().Be(
            (PostgresErrorCodes.UniqueViolation, "UX_EvidenciasInbound_CorrigeEvidencia"), "ya la corrige otra");
        foreach (var valor in new[] { "NULL", $"'{Guid.NewGuid()}'" })
            (await ErrorBajoRuntimeAsync($"UPDATE \"EvidenciasInbound\" SET \"CorrigeEvidenciaId\" = {valor} WHERE \"Id\" = '{correccion}'"))
                .Should().Be((PostgresErrorCodes.InsufficientPrivilege, (string?)null), "el enlace no cambia una vez escrito");
        (await ErrorBajoRuntimeAsync($"UPDATE \"EvidenciasInbound\" SET \"Estado\" = 'Aceptada' WHERE \"Id\" = '{noApto}'"))
            .Should().Be((PostgresErrorCodes.CheckViolation, "TR_EvidenciasInbound_Corregida"));
        (await ErrorBajoRuntimeAsync($"UPDATE \"EvidenciasInbound\" SET \"Estado\" = 'Rechazada' WHERE \"Id\" = '{correccion}'"))
            .Should().BeNull("control: la corrección sí puede rechazarse");
        var propia = await EjecutarComoPropietarioAsync(
            $"UPDATE \"EvidenciasInbound\" SET \"CorrigeEvidenciaId\" = \"Id\" WHERE \"Id\" = '{aceptada}'");
        (propia!.SqlState, propia.ConstraintName).Should().Be(
            (PostgresErrorCodes.CheckViolation, "CK_EvidenciasInbound_CorreccionDeOtraConclusion"));
    }

    [Fact]
    public async Task Otro_Tenant_no_puede_corregir_ni_enlazar_una_evidencia_ajena()
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        var noApto = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true);

        await using var ajeno = Contexto(_otro.Id, Guid.NewGuid());
        ajeno.EvidenciasInbound.Add(Conclusion(ConclusionAptitud.Apto, corrige: noApto));

        var error = (await FluentActions.Awaiting(() => ajeno.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
            .Which.InnerException.Should().BeOfType<PostgresException>().Subject;
        (error.SqlState, error.ConstraintName).Should().Be((PostgresErrorCodes.CheckViolation, NoProcede));
    }

    [Fact]
    public async Task Dos_registros_ordinarios_del_mismo_original_siguen_chocando_y_las_correcciones_no()
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        var noApto = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true, documento: _aptitudMarcada);

        (await ErrorAlInsertarAsync(null, documento: _aptitudMarcada)).Should().Be(
            (PostgresErrorCodes.UniqueViolation, "IX_EvidenciasInbound_TenantId_Contrato_DocumentoOrigen"));
        // La versión anterior de la aplicación no nombra la columna.
        (await ErrorBajoRuntimeAsync($$"""
            INSERT INTO "EvidenciasInbound" ({{ColumnasSinEnlace}})
            SELECT {{ColumnasSinEnlace.Replace("\"Id\"", "gen_random_uuid()", StringComparison.Ordinal)}} FROM "EvidenciasInbound" WHERE "Id" = '{{noApto}}'
            """)).Should().Be((PostgresErrorCodes.UniqueViolation, "IX_EvidenciasInbound_TenantId_Contrato_DocumentoOrigen"));

        var segunda = await ConclusionAsync(ConclusionAptitud.Apto, rechazada: true, corrige: noApto, documento: _aptitudMarcada);
        (await ErrorAlInsertarAsync(segunda, documento: _aptitudMarcada)).Should().BeNull("el mismo original se vuelve a leer en cada corrección");
    }

    [Theory]
    [InlineData("NoApto-", false)]
    [InlineData("NoApto- Apto+", true)]
    [InlineData("NoApto- NoApto+", false)]
    [InlineData("NoApto- Apto-", false)]
    [InlineData("NoApto- Apto- Apto+", true)]
    [InlineData("NoApto- Apto- Apto-", false)]
    [InlineData("NoApto- Apto- NoApto- Apto+", true)]
    public async Task La_lista_del_Centro_y_la_consulta_de_reversion_deciden_por_la_ultima_correccion(string cadena, bool entra)
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        await ExigirElCertificadoAsync();
        // Un «Apto» anterior: si el «No apto» dejara de contar al rechazarlo, la persona entraría.
        await ConclusionAsync(ConclusionAptitud.Apto, rechazada: false, meses: 3);
        var momento = DateTime.UtcNow;
        List<Guid> noAptosRechazados = [];
        Guid? anterior = null;
        foreach (var eslabon in cadena.Split(' '))
        {
            var conclusion = Enum.Parse<ConclusionAptitud>(eslabon[..^1]);
            anterior = await ConclusionAsync(conclusion, rechazada: eslabon[^1] == '-', corrige: anterior, momento: momento);
            if (conclusion == ConclusionAptitud.NoApto && eslabon[^1] == '-')
                noAptosRechazados.Add(anterior.Value);
        }

        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        (await new EvaluadorAptitudInbound(gestion, gestion, gestion, gestion, Alcance()).EvaluarAsync(_contrato.CentroId, null, default))
            .Trabajadores.Single(t => t.Dto.TrabajadorId == _ana).Dto.Estado
            .Should().Be(entra ? EstadoAptitudInbound.Apto : EstadoAptitudInbound.NoApto);
        (await EnCorreccionAsync()).Should().BeEquivalentTo(cadena[^1] == '-' ? noAptosRechazados : [],
            "solo las que bloquean por estar en corrección, no las que bloquean por una «No apto» Aceptada");
    }

    [Theory]
    [InlineData(false, EstadoAptitudInbound.NoApto)]
    [InlineData(true, EstadoAptitudInbound.Apto)]
    public async Task Un_certificado_devuelto_sin_conclusion_ni_acredita_ni_bloquea(bool conOtroApto, EstadoAptitudInbound esperado)
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        await ExigirElCertificadoAsync();
        if (conOtroApto)
            await ConclusionAsync(ConclusionAptitud.Apto, rechazada: false, meses: 3);
        var devuelta = await DevueltaAsync();

        await using (var gestion = Contexto(_lector.Id, _usuarioLector))
        {
            var ana = (await new EvaluadorAptitudInbound(gestion, gestion, gestion, gestion, Alcance()).EvaluarAsync(_contrato.CentroId, null, default))
                .Trabajadores.SingleOrDefault(t => t.Dto.TrabajadorId == _ana);
            // Sin nada Aceptado la persona no llega a la lista: tampoco la acredita.
            (ana?.Dto.Estado ?? EstadoAptitudInbound.NoApto).Should().Be(esperado);
        }

        (await EnCorreccionAsync()).Should().BeEmpty("no consta que dijera «No apto»");
        (await ErrorBajoRuntimeAsync($"UPDATE \"EvidenciasInbound\" SET \"Estado\" = 'Aceptada' WHERE \"Id\" = '{devuelta}'"))
            .Should().Be((PostgresErrorCodes.CheckViolation, "CK_EvidenciasInbound_ArchivoSegunConclusion"));
        foreach (var cambio in new[]
                 {
                     "\"ArchivoUrl\" = 'a.pdf', \"HuellaSha256\" = repeat('a', 64)",
                     "\"MotivoRechazo\" = NULL",
                     "\"CausaRechazo\" = NULL",
                 })
            (await EjecutarComoPropietarioAsync($"UPDATE \"EvidenciasInbound\" SET {cambio} WHERE \"Id\" = '{devuelta}'"))!
                .SqlState.Should().Be(PostgresErrorCodes.CheckViolation, cambio);
    }

    [Fact]
    public async Task Una_devuelta_solo_se_corrige_desde_el_mismo_original_y_su_No_apto_bloquea()
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        await ExigirElCertificadoAsync();
        await ConclusionAsync(ConclusionAptitud.Apto, rechazada: false, meses: 3);
        var devuelta = await DevueltaAsync();

        (await ErrorAlInsertarAsync(devuelta, documento: await OtroOriginalAsync())).Should().Be(
            (PostgresErrorCodes.CheckViolation, NoProcede), "es otro original");
        await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: false, corrige: devuelta, documento: _aptitudMarcada);

        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        (await new EvaluadorAptitudInbound(gestion, gestion, gestion, gestion, Alcance()).EvaluarAsync(_contrato.CentroId, null, default))
            .Trabajadores.Single(t => t.Dto.TrabajadorId == _ana).Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
    }

    [Fact]
    public async Task Una_correccion_y_una_vuelta_a_Aceptada_simultaneas_no_dejan_dos_conclusiones_vigentes()
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        var noApto = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true, documento: _aptitudMarcada);
        await using var corrige = Contexto(_lector.Id, _usuarioLector);
        await using var transaccion = await corrige.Database.BeginTransactionAsync();
        corrige.EvidenciasInbound.Add(Conclusion(ConclusionAptitud.Apto, corrige: noApto));
        await corrige.SaveChangesAsync();

        var reactivar = ErrorBajoRuntimeAsync($"UPDATE \"EvidenciasInbound\" SET \"Estado\" = 'Aceptada' WHERE \"Id\" = '{noApto}'");
        (await Task.WhenAny(reactivar, Task.Delay(TimeSpan.FromSeconds(1)))).Should().NotBe(reactivar, "espera a la corrección");
        await transaccion.CommitAsync();

        (await reactivar).Should().Be((PostgresErrorCodes.CheckViolation, "TR_EvidenciasInbound_Corregida"));
    }

    [Fact]
    public async Task Una_vuelta_a_Aceptada_sin_confirmar_hace_esperar_a_la_correccion_y_la_impide()
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        var noApto = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true, documento: _aptitudMarcada);
        await using var reactiva = Contexto(_lector.Id, _usuarioLector);
        await using var transaccion = await reactiva.Database.BeginTransactionAsync();
        (await reactiva.Database.ExecuteSqlAsync($"""UPDATE "EvidenciasInbound" SET "Estado" = 'Aceptada' WHERE "Id" = {noApto}"""))
            .Should().Be(1);

        var corregir = ErrorAlInsertarAsync(noApto);
        (await Task.WhenAny(corregir, Task.Delay(TimeSpan.FromSeconds(1)))).Should().NotBe(corregir, "espera a la otra transacción");
        await transaccion.CommitAsync();

        (await corregir).Should().Be((PostgresErrorCodes.CheckViolation, NoProcede));
    }

    [Fact]
    public async Task La_identidad_que_se_coteja_al_entrar_es_la_de_una_Aceptada_aunque_haya_un_No_apto_en_correccion_posterior()
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        await ExigirElCertificadoAsync();
        var ahora = DateTime.UtcNow;
        var apto = await ConclusionAsync(ConclusionAptitud.Apto, rechazada: false, meses: 1, momento: ahora.AddMinutes(-5));
        var noApto = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true, meses: 2, momento: ahora);

        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        await using var transaccion = await gestion.Database.BeginTransactionAsync();
        var evaluacion = await new EvaluadorAptitudInbound(gestion, gestion, gestion, gestion, Alcance()).EvaluarAsync(_contrato.CentroId, _ana, default);
        evaluacion.Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "el «Apto» es posterior");
        evaluacion.Identidades[(_ana, _contrato.Id)].Id.Should().Be(apto);
        (await CotejarAsync(apto)).Should().ContainSingle().Which.TrabajadorId.Should().Be(_ana);
        (await CotejarAsync(noApto)).Should().BeEmpty("control: la base solo coteja con una Aceptada");

        Task<IReadOnlyList<AsignacionIndividualConfirmada>> CotejarAsync(Guid evidencia) =>
            ((IContratosAccesoQueryContext)gestion).ListarAsignacionesConfirmadasAsync(
                _contratista.Id, _contrato.CentroId, _ana, default, cotejarIdentidad: true, evidenciaParaEmitir: evidencia);
    }

    private const string ColumnasSinEnlace = """
        "Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "AutorizacionId", "TipoDocumentoId",
        "TrabajadorOrigenId", "SujetoNombre", "SujetoDocumentoIdentidad", "FechaEmision", "FechaVencimiento", "ArchivoUrl",
        "HuellaSha256", "SoloConclusionAptitud", "ConclusionAptitud", "ValidadaPorUsuarioId", "ValidadaEnUtc", "Estado",
        "CreadoEnUtc", "EstaEliminado", "Version"
        """;

    private EvidenciaInbound Conclusion(ConclusionAptitud conclusion, Guid? corrige = null, Guid? trabajador = null, Guid? documento = null,
        Guid? contrato = null, Guid? tenantOrigen = null, Guid? tipo = null, int meses = 2, DateTime? momento = null)
    {
        var evidencia = EvidenciaInbound.Registrar(
            new(contrato ?? _contrato.Id, tenantOrigen ?? _contratista.Id, documento ?? _aptitudMarcada, _autorizacion), tipo ?? _tipoAptitudX,
            new(trabajador ?? _ana, "Ana Pérez", "12345678Z"), _hoy.AddMonths(-meses), null, true, conclusion,
            new($"{_lector.Id:N}/{Guid.NewGuid():N}.pdf", new string('c', 64)), _usuarioLector, momento ?? DateTime.UtcNow);
        // Ningún comando enlaza todavía una corrección.
        typeof(EvidenciaInbound).GetProperty(nameof(EvidenciaInbound.CorrigeEvidenciaId))!.SetValue(evidencia, corrige);
        return evidencia;
    }

    private async Task<Guid> ConclusionAsync(ConclusionAptitud conclusion, bool rechazada, Guid? corrige = null, Guid? trabajador = null,
        Guid? documento = null, int meses = 2, DateTime? momento = null)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var evidencia = Conclusion(conclusion, corrige, trabajador, documento ?? (corrige is null ? await OtroOriginalAsync() : null), meses: meses,
            momento: momento);
        if (rechazada)
            evidencia.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _usuarioLector, evidencia.ValidadaEnUtc);
        contexto.EvidenciasInbound.Add(evidencia);
        await contexto.SaveChangesAsync();
        return evidencia.Id;
    }

    // Ningún comando devuelve todavía un certificado: la fila es la que escribirá la versión siguiente.
    internal async Task DevolverConEscrituraAbiertaAsync()
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        await DevueltaAsync();
    }

    internal async Task<Guid> DevueltaAsync()
    {
        var id = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true, documento: _aptitudMarcada);
        (await EjecutarComoPropietarioAsync(
            $"UPDATE \"EvidenciasInbound\" SET \"ConclusionAptitud\" = NULL, \"ArchivoUrl\" = NULL, \"HuellaSha256\" = NULL WHERE \"Id\" = '{id}'"))
            .Should().BeNull("control: la base admite un certificado devuelto");
        return id;
    }

    // Cada original admite un solo registro ordinario por contrato, y una Aceptada exige que el original se pueda leer.
    private async Task<Guid> OtroOriginalAsync()
    {
        await using var origen = Contexto(_contratista.Id, _usuarioContratista);
        var tipo = await origen.Documentos.Where(d => d.Id == _aptitudMarcada).Select(d => d.TipoDocumentoId).SingleAsync();
        var otro = Documento.DeTrabajador(_ana, tipo, _hoy.AddMonths(-1), VigenciaDocumento.VenceEl(_hoy.AddYears(1)), _referenciaAptitud);
        origen.Documentos.Add(otro);
        await origen.SaveChangesAsync();
        return otro.Id;
    }

    private async Task<(string SqlState, string? Restriccion)?> ErrorAlInsertarAsync(Guid? corrige, Guid? documento = null, Guid? contrato = null,
        Guid? tenantOrigen = null, Guid? tipo = null)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var evidencia = Conclusion(ConclusionAptitud.Apto, corrige, documento: documento, contrato: contrato, tenantOrigen: tenantOrigen, tipo: tipo);
        // Nace Rechazada para que solo decida la regla de la corrección, no la que exige leer el original.
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _usuarioLector, evidencia.ValidadaEnUtc);
        contexto.EvidenciasInbound.Add(evidencia);
        try
        {
            await contexto.SaveChangesAsync();
            return null;
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException postgres)
        {
            return (postgres.SqlState, postgres.ConstraintName);
        }
    }

    private async Task<(string SqlState, string? Restriccion)?> ErrorBajoRuntimeAsync(string sentencia)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        try
        {
            (await contexto.Database.ExecuteSqlRawAsync(sentencia)).Should().Be(1, "control: la sentencia encuentra su fila");
            return null;
        }
        catch (PostgresException error)
        {
            return (error.SqlState, error.ConstraintName);
        }
    }

    private async Task ExigirElCertificadoAsync()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var aptitud = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoAptitudX);
        // La siembra ya lo pide en este Centro. Aquí debe bloquear el acceso y tener vigencia fija.
        var plantilla = await contexto.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.CentroId == _contrato.CentroId && p.Activa);
        var certificado = plantilla.Requisitos.Single(r => r.TipoDocumentoId == aptitud.Id && r.Activo);
        plantilla.EditarRequisito(certificado.Id, aptitud, requisitoBase: null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        certificado.BloqueaAcceso.Should().BeTrue();
        await contexto.SaveChangesAsync();
    }

    private async Task<List<Guid>> EnCorreccionAsync()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand(CorreccionEvidenciasInbound.EnCorreccion, propietario);
        await using var filas = await orden.ExecuteReaderAsync();
        List<Guid> encontradas = [];
        while (await filas.ReadAsync())
        {
            filas.GetGuid(0).Should().Be(_lector.Id);
            encontradas.Add(filas.GetGuid(1));
        }

        return encontradas;
    }

    internal async Task CorregirAsync()
    {
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        var noApto = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true);
        await ConclusionAsync(ConclusionAptitud.Apto, rechazada: false, corrige: noApto);
    }
}

// Migra desde cero, como ReversionReingresoTests.
public sealed class ReversionCorreccionTests : IAsyncLifetime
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
    [InlineData("correccion", "CK_Reversion_SinCorrecciones")]
    [InlineData("devuelta", "CK_Reversion_SinDevueltas")]
    [InlineData(null, null)]
    public async Task El_Down_se_niega_con_correcciones_o_devueltas_y_sin_ellas_se_revierte_y_se_reaplica(string? queda, string? restriccion)
    {
        if (queda == "correccion")
            await _escenario.CorregirAsync();
        else if (queda == "devuelta")
            await _escenario.DevolverConEscrituraAbiertaAsync();

        await using var propietario = _escenario.ContextoDeMigracion();
        var migrador = propietario.GetService<IMigrator>();
        var todas = propietario.Database.GetMigrations().ToList();
        var posicion = todas.FindIndex(m => m.EndsWith("_AnadeCorreccionEvidenciasInbound", StringComparison.Ordinal));
        await migrador.MigrateAsync(todas[posicion]);
        var revertir = () => migrador.MigrateAsync(todas[posicion - 1]);

        if (queda is not null)
        {
            var error = (await revertir.Should().ThrowAsync<PostgresException>()).Which;
            (error.SqlState, error.ConstraintName).Should().Be((PostgresErrorCodes.CheckViolation, restriccion));
            (await propietario.Database.GetAppliedMigrationsAsync()).Last().Should().Be(todas[posicion]);
            return;
        }

        await revertir();
        (await propietario.Database.GetAppliedMigrationsAsync()).Last().Should().Be(todas[posicion - 1]);
        await migrador.MigrateAsync();
        (await propietario.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
    }
}
