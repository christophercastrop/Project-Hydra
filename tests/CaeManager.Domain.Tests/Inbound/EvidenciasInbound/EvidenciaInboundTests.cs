using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.EvidenciasInbound;

/// <summary>
/// Invariantes de la copia de evidencia validada de Inbound M1 (PR 4): la evidencia de «solo conclusión de aptitud» nunca
/// lleva archivo ni huella y sí la conclusión, el Trabajador y su documento de identidad; cualquier otra lleva el archivo
/// copiado y su SHA-256 y ninguna conclusión. La base repite la regla con CK_EvidenciasInbound_ArchivoSegunConclusion
/// (EvidenciasInboundBajoRuntimeTests).
/// </summary>
public class EvidenciaInboundTests
{
    private static readonly DateOnly Emision = new(2026, 3, 1);
    private static readonly string Huella = new('a', 64);
    private static readonly EvidenciaInbound.Procedencia Procedencia = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly EvidenciaInbound.Sujeto Trabajador = new(Guid.NewGuid(), "Ana Pérez", "12345678Z");

    [Fact]
    public void La_sustitucion_conserva_el_vinculo_de_la_lectura_salvo_en_solo_conclusion()
    {
        var anterior = Guid.NewGuid();
        var nueva = EvidenciaInbound.Registrar(Procedencia, Guid.NewGuid(), Trabajador, Emision, null,
            false, null, new("copia.pdf", Huella), Guid.NewGuid(), DateTime.UtcNow, evidenciaAnteriorId: anterior);
        nueva.EvidenciaAnteriorId.Should().Be(anterior);

        var medica = EvidenciaInbound.Registrar(Procedencia, Guid.NewGuid(), Trabajador, Emision, null,
            true, ConclusionAptitud.Apto, new("apto.pdf", Huella), Guid.NewGuid(), DateTime.UtcNow, evidenciaAnteriorId: anterior);
        medica.EvidenciaAnteriorId.Should().BeNull();
    }

    [Fact]
    public void La_revalidacion_exige_la_fecha_del_original_estrictamente_posterior_al_corte()
    {
        var corte = new DateTime(2026, 3, 5, 12, 0, 0, DateTimeKind.Utc);
        EvidenciaInbound Registrar(DateTime? subida) => EvidenciaInbound.Registrar(
            Procedencia, Guid.NewGuid(), Trabajador, Emision, null, true, ConclusionAptitud.Apto, new("apto.pdf", Huella), Guid.NewGuid(), corte.AddMinutes(2), subida, corte);

        foreach (var subida in new DateTime?[] { null, corte.AddSeconds(-1), corte })
            FluentActions.Invoking(() => Registrar(subida)).Should().Throw<ArgumentException>().WithParameterName("subidoEnUtc");

        var nueva = Registrar(corte.AddTicks(10));
        nueva.EsRevalidacionPorCorte.Should().BeTrue();
        nueva.SubidoEnUtc.Should().Be(corte.AddTicks(10));
        NoMedica().EsRevalidacionPorCorte.Should().BeFalse();
    }

    [Theory]
    [InlineData(MotivoDevolucionCertificado.FechaEmision, "La fecha de emisión no coincide con la del certificado.")]
    [InlineData(MotivoDevolucionCertificado.FechaVencimiento, "La fecha de vencimiento no coincide con la del certificado.")]
    [InlineData(MotivoDevolucionCertificado.AmbasFechas, "Las fechas de emisión y de vencimiento no coinciden con las del certificado.")]
    public void Un_certificado_devuelto_nace_rechazado_con_motivo_fijo_y_sin_conclusion_ni_archivo(MotivoDevolucionCertificado motivo, string literal)
    {
        var devuelto = Devuelto(motivo);

        (devuelto.Estado, devuelto.CausaRechazo, devuelto.MotivoRechazo)
            .Should().Be((EstadoEvidenciaInbound.Rechazada, CausaRechazoEvidenciaInbound.DatosErroneos, literal));
        (devuelto.SoloConclusionAptitud, devuelto.ConclusionAptitud, devuelto.ArchivoUrl, devuelto.HuellaSha256)
            .Should().Be((true, (ConclusionAptitud?)null, (string?)null, (string?)null));
        devuelto.EsCertificadoDevuelto.Should().BeTrue();
        devuelto.RechazadaPorUsuarioId.Should().Be(devuelto.ValidadaPorUsuarioId);

        var volverAValidar = () => devuelto.Validar(Guid.NewGuid(), DateTime.UtcNow.AddMinutes(1));
        volverAValidar.Should().Throw<InvalidOperationException>().WithMessage("*no guarda su conclusión*");
        devuelto.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
    }

    [Fact]
    public void Solo_es_certificado_devuelto_el_que_no_tiene_conclusion()
    {
        var rechazado = Medica();
        rechazado.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee.", Guid.NewGuid(), DateTime.UtcNow.AddMinutes(1));

        rechazado.EsCertificadoDevuelto.Should().BeFalse();
        NoMedica().EsCertificadoDevuelto.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, "12345678Z")]
    [InlineData(true, null)]
    public void Devolver_un_certificado_exige_un_Trabajador_con_documento_de_identidad(bool conTrabajador, string? documento)
    {
        var devolver = () => Devuelto(sujeto: new(conTrabajador ? Guid.NewGuid() : null, "Ana Pérez", documento));

        devolver.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Devolver_un_certificado_exige_un_motivo_de_la_lista()
    {
        var devolver = () => Devuelto((MotivoDevolucionCertificado)99);

        devolver.Should().Throw<ArgumentException>().WithParameterName("motivo");
    }

    private static EvidenciaInbound Devuelto(
        MotivoDevolucionCertificado motivo = MotivoDevolucionCertificado.AmbasFechas, EvidenciaInbound.Sujeto? sujeto = null) =>
        EvidenciaInbound.DevolverCertificado(
            Procedencia, Guid.NewGuid(), sujeto ?? Trabajador, Emision, Emision.AddYears(1), motivo, Guid.NewGuid(), DateTime.UtcNow);

    private static EvidenciaInbound NoMedica(EvidenciaInbound.Sujeto? sujeto = null) =>
        EvidenciaInbound.Registrar(
            Procedencia, Guid.NewGuid(), sujeto ?? Trabajador, Emision, Emision.AddYears(1), soloConclusionAptitud: false,
            conclusion: null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", Huella), Guid.NewGuid(),
            DateTime.UtcNow);

    private static EvidenciaInbound Medica(ConclusionAptitud conclusion = ConclusionAptitud.Apto, EvidenciaInbound.Sujeto? sujeto = null) =>
        EvidenciaInbound.Registrar(
            Procedencia, Guid.NewGuid(), sujeto ?? Trabajador, Emision, null, soloConclusionAptitud: true, conclusion, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/apto.pdf", Huella),
            Guid.NewGuid(), DateTime.UtcNow);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void La_auditoria_protege_la_identidad_y_la_conclusion_de_aptitud(bool medica)
    {
        var evidencia = medica ? Medica() : NoMedica();

        var auditoria = Assert.IsAssignableFrom<IPropiedadesSensiblesAuditoria>(evidencia);
        auditoria.PropiedadesSensiblesAuditoria
            .Should().BeEquivalentTo(medica
                ? ["SujetoNombre", "SujetoDocumentoIdentidad", "ConclusionAptitud", "MotivoRechazo",
                    "CriteriosIncumplidos", "IdentidadConfirmada", "FechaEmision", "FechaVencimiento"]
                : (string[])["SujetoNombre", "SujetoDocumentoIdentidad", "ConclusionAptitud", "MotivoRechazo",
                    "CriteriosIncumplidos", "IdentidadConfirmada"]);
        typeof(EvidenciaInbound).GetProperty(nameof(IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria))
            .Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void El_identificador_del_Trabajador_no_puede_estar_vacio(bool medica)
    {
        var sujeto = Trabajador with { TrabajadorOrigenId = Guid.Empty };

        var registrar = () => medica ? Medica(sujeto: sujeto) : NoMedica(sujeto);

        registrar.Should().Throw<ArgumentException>().WithMessage("*Trabajador*");
    }

    [Fact]
    public void Una_evidencia_no_medica_nace_aceptada_con_su_archivo_su_huella_y_su_procedencia()
    {
        var evidencia = NoMedica();

        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        evidencia.ArchivoUrl.Should().NotBeNull();
        evidencia.HuellaSha256.Should().Be(Huella);
        evidencia.ConclusionAptitud.Should().BeNull();
        evidencia.SoloConclusionAptitud.Should().BeFalse();
        (evidencia.ContratoAccesoId, evidencia.TenantOrigenId, evidencia.DocumentoOrigenId, evidencia.AutorizacionId)
            .Should().Be((Procedencia.ContratoAccesoId, Procedencia.TenantOrigenId, Procedencia.DocumentoOrigenId, Procedencia.AutorizacionId));
        (evidencia.SujetoNombre, evidencia.SujetoDocumentoIdentidad).Should().Be(("Ana Pérez", "12345678Z"));
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto)]
    [InlineData(ConclusionAptitud.AptoConRestricciones)]
    [InlineData(ConclusionAptitud.NoApto)]
    public void Una_evidencia_de_solo_conclusion_guarda_la_conclusion_y_la_copia(ConclusionAptitud conclusion)
    {
        var evidencia = Medica(conclusion);

        evidencia.SoloConclusionAptitud.Should().BeTrue();
        evidencia.ConclusionAptitud.Should().Be(conclusion);
        evidencia.ArchivoUrl.Should().EndWith("/apto.pdf");
        evidencia.HuellaSha256.Should().Be(Huella);
        evidencia.SujetoDocumentoIdentidad.Should().Be("12345678Z");
    }

    [Fact]
    public void Una_evidencia_de_solo_conclusion_nueva_exige_la_copia_del_certificado_con_su_huella()
    {
        EvidenciaInbound Registrar(EvidenciaInbound.ArchivoCopiado? archivo) => EvidenciaInbound.Registrar(
            Procedencia, Guid.NewGuid(), Trabajador, Emision, null, soloConclusionAptitud: true, ConclusionAptitud.Apto,
            archivo, Guid.NewGuid(), DateTime.UtcNow);

        FluentActions.Invoking(() => Registrar(null)).Should().Throw<InvalidOperationException>().WithMessage("*archivo copiado*");
        FluentActions.Invoking(() => Registrar(new(" ", Huella))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Registrar(new("apto.pdf", "sin huella"))).Should().Throw<ArgumentException>();
        Registrar(new("apto.pdf", Huella)).HuellaSha256.Should().Be(Huella);
    }

    [Fact]
    public void Una_evidencia_de_solo_conclusion_exige_la_conclusion()
    {
        var registrar = () => EvidenciaInbound.Registrar(
            Procedencia, Guid.NewGuid(), Trabajador, Emision, null, soloConclusionAptitud: true, conclusion: null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/apto.pdf", Huella),
            Guid.NewGuid(), DateTime.UtcNow);

        registrar.Should().Throw<InvalidOperationException>().WithMessage("*conclusión transcrita*");
    }

    [Theory]
    [InlineData(false, "12345678Z")]
    [InlineData(true, null)]
    [InlineData(true, " ")]
    public void Una_evidencia_de_solo_conclusion_es_de_un_Trabajador_con_documento_de_identidad(bool conTrabajador, string? documento)
    {
        var registrar = () => EvidenciaInbound.Registrar(
            Procedencia, Guid.NewGuid(), new(conTrabajador ? Guid.NewGuid() : null, "Ana Pérez", documento), Emision, null,
            soloConclusionAptitud: true, ConclusionAptitud.Apto, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/apto.pdf", Huella), Guid.NewGuid(), DateTime.UtcNow);

        registrar.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Una_evidencia_no_medica_no_lleva_conclusion_y_si_archivo()
    {
        var conConclusion = () => EvidenciaInbound.Registrar(
            Procedencia, Guid.NewGuid(), Trabajador, Emision, null, soloConclusionAptitud: false, ConclusionAptitud.Apto,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", Huella), Guid.NewGuid(), DateTime.UtcNow);
        var sinArchivo = () => EvidenciaInbound.Registrar(
            Procedencia, Guid.NewGuid(), Trabajador, Emision, null, soloConclusionAptitud: false, conclusion: null, archivo: null,
            Guid.NewGuid(), DateTime.UtcNow);

        conConclusion.Should().Throw<InvalidOperationException>().WithMessage("*Solo una evidencia de solo conclusión*");
        sinArchivo.Should().Throw<InvalidOperationException>().WithMessage("*archivo copiado y su huella*");
    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("abc")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void La_huella_es_un_SHA256_hexadecimal_en_minusculas(string huella)
    {
        var registrar = () => EvidenciaInbound.Registrar(
            Procedencia, Guid.NewGuid(), Trabajador, Emision, null, soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", huella), Guid.NewGuid(), DateTime.UtcNow);

        registrar.Should().Throw<ArgumentException>().WithMessage("*SHA-256*");
    }

    [Fact]
    public void El_vencimiento_no_puede_ser_anterior_a_la_emision()
    {
        var registrar = () => EvidenciaInbound.Registrar(
            Procedencia, Guid.NewGuid(), Trabajador, Emision, Emision.AddDays(-1), soloConclusionAptitud: false,
            conclusion: null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", Huella), Guid.NewGuid(),
            DateTime.UtcNow);

        registrar.Should().Throw<ArgumentException>().WithMessage("*vencimiento*");
    }

    [Fact]
    public void Un_Documento_de_Empresa_tiene_sujeto_sin_Trabajador()
    {
        var evidencia = NoMedica(new(null, "Contratas del Norte SL", "B12345678"));

        evidencia.TrabajadorOrigenId.Should().BeNull();
        evidencia.SujetoNombre.Should().Be("Contratas del Norte SL");
    }

    [Fact]
    public void Rechazar_lleva_a_rechazada_con_causa_motivo_y_autor_y_validar_la_devuelve_a_aceptada()
    {
        var evidencia = NoMedica();
        var revisor = Guid.NewGuid();
        var momento = evidencia.ValidadaEnUtc.AddHours(1);

        evidencia.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "El NIE no coincide", revisor, momento);

        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        (evidencia.CausaRechazo, evidencia.MotivoRechazo, evidencia.RechazadaPorUsuarioId, evidencia.RechazadaEnUtc)
            .Should().Be((CausaRechazoEvidenciaInbound.DatosErroneos, "El NIE no coincide", revisor, momento));

        var validador = Guid.NewGuid();
        evidencia.Validar(validador, momento.AddHours(1));

        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        (evidencia.ValidadaPorUsuarioId, evidencia.ValidadaEnUtc).Should().Be((validador, momento.AddHours(1)));
    }

    [Fact]
    public void Rechazar_respeta_la_ultima_validacion_y_admite_el_mismo_instante()
    {
        var evidencia = NoMedica();
        var instante = evidencia.ValidadaEnUtc;
        var revisor = Guid.NewGuid();
        void Rechazar(DateTime cuando) => evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", revisor, cuando);

        FluentActions.Invoking(() => Rechazar(instante.AddTicks(-1))).Should().Throw<ArgumentException>();
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        evidencia.CausaRechazo.Should().BeNull();
        evidencia.MotivoRechazo.Should().BeNull();
        evidencia.RechazadaPorUsuarioId.Should().BeNull();
        evidencia.RechazadaEnUtc.Should().BeNull();

        Rechazar(instante);
        evidencia.Validar(Guid.NewGuid(), instante.AddHours(1));
        FluentActions.Invoking(() => Rechazar(instante)).Should().Throw<ArgumentException>();
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        evidencia.RechazadaEnUtc.Should().Be(instante);
    }

    [Fact]
    public void Revalidar_respeta_el_ultimo_rechazo_y_admite_el_mismo_instante()
    {
        var evidencia = NoMedica();
        var validacion = (evidencia.ValidadaPorUsuarioId, evidencia.ValidadaEnUtc);
        var rechazo = evidencia.ValidadaEnUtc.AddHours(1);
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", Guid.NewGuid(), rechazo);

        evidencia.Invoking(e => e.Validar(Guid.NewGuid(), rechazo.AddTicks(-1))).Should().Throw<ArgumentException>();
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        (evidencia.ValidadaPorUsuarioId, evidencia.ValidadaEnUtc).Should().Be(validacion);

        evidencia.Validar(Guid.NewGuid(), rechazo);
        evidencia.ValidadaEnUtc.Should().Be(rechazo);
    }

    [Fact]
    public void No_hay_transiciones_nuevas_rechazar_dos_veces_o_validar_lo_aceptado_se_rechaza()
    {
        var evidencia = NoMedica();

        evidencia.Invoking(e => e.Validar(Guid.NewGuid(), DateTime.UtcNow)).Should().Throw<InvalidOperationException>();
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", Guid.NewGuid(), DateTime.UtcNow);
        evidencia.Invoking(e => e.Rechazar(CausaRechazoEvidenciaInbound.Otro, "Otra vez", Guid.NewGuid(), DateTime.UtcNow))
            .Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rechazar_exige_motivo(string motivo)
    {
        var evidencia = NoMedica();

        evidencia.Invoking(e => e.Rechazar(CausaRechazoEvidenciaInbound.Otro, motivo, Guid.NewGuid(), DateTime.UtcNow))
            .Should().Throw<ArgumentException>();
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
    }
}
