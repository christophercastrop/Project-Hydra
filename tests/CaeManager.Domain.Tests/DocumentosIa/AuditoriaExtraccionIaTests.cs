using CaeManager.Domain.DocumentosIa;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.DocumentosIa;

public class AuditoriaExtraccionIaTests
{
    private static string HashDeEjemplo() => new('b', AuditoriaExtraccionIa.LongitudHash);

    [Fact]
    public void Crea_un_registro_de_auditoria_con_los_datos_esperados()
    {
        var auditoria = AuditoriaExtraccionIa.Crear(
            HashDeEjemplo(), "Póliza de seguro", "mistral-ocr+anthropic", tiempoProcesamientoMs: 1500,
            costeEstimadoOcr: 0.008m, costeEstimado: 0.03m, numeroPaginas: 3, confianzaGeneral: 92, incidencias: null);

        auditoria.HashSha256.Should().Be(HashDeEjemplo());
        auditoria.TipoEsperado.Should().Be("Póliza de seguro");
        auditoria.ProveedorCodigo.Should().Be("mistral-ocr+anthropic");
        auditoria.TiempoProcesamientoMs.Should().Be(1500);
        auditoria.CosteEstimadoOcr.Should().Be(0.008m);
        auditoria.CosteEstimado.Should().Be(0.03m);
        auditoria.NumeroPaginas.Should().Be(3);
        auditoria.ConfianzaGeneral.Should().Be(92);
    }

    [Fact]
    public void Registra_siempre_la_version_de_pipeline_vigente_aunque_no_se_indique()
    {
        var auditoria = AuditoriaExtraccionIa.Crear(
            HashDeEjemplo(), "Certificado", "cache", 5, null, null, 1, 90, "Resultado servido desde caché documental.");

        auditoria.VersionPipeline.Should().Be(ExtraccionIaCache.VersionPipelineActual,
            "es lo que permite saber bajo qué prompt/esquema se procesó, incluso en un acierto de caché");
    }

    [Fact]
    public void Guarda_el_modelo_exacto_el_request_id_y_los_proveedores_invocados()
    {
        var auditoria = AuditoriaExtraccionIa.Crear(
            HashDeEjemplo(), "Póliza de seguro", "gemini", 1500, 0.008m, 0.03m, 3, 92, null,
            modeloExacto: "gemini-3.5-flash-002", requestId: "x-goog-request-id=abc123", proveedoresInvocados: "anthropic,gemini");

        auditoria.ModeloExacto.Should().Be("gemini-3.5-flash-002");
        auditoria.RequestId.Should().Be("x-goog-request-id=abc123");
        auditoria.ProveedoresInvocados.Should().Be("anthropic,gemini");
    }

    [Fact]
    public void El_modelo_exacto_el_request_id_y_los_proveedores_invocados_quedan_nulos_por_defecto()
    {
        var auditoria = AuditoriaExtraccionIa.Crear(HashDeEjemplo(), "Certificado", "ninguno", 100, null, null, 1, 0, "fallo de clasificación");

        auditoria.ModeloExacto.Should().BeNull();
        auditoria.RequestId.Should().BeNull();
        auditoria.ProveedoresInvocados.Should().BeNull();
    }

    [Fact]
    public void Trunca_el_modelo_exacto_por_encima_de_la_longitud_maxima()
    {
        var modeloLargo = new string('m', AuditoriaExtraccionIa.LongitudMaximaModeloExacto + 20);

        var auditoria = AuditoriaExtraccionIa.Crear(
            HashDeEjemplo(), "Certificado", "gemini", 100, null, null, 1, 80, null, modeloExacto: modeloLargo);

        auditoria.ModeloExacto.Should().HaveLength(AuditoriaExtraccionIa.LongitudMaximaModeloExacto);
    }

    [Fact]
    public void Permite_costes_nulos_cuando_el_proveedor_no_los_calcula()
    {
        var auditoria = AuditoriaExtraccionIa.Crear(
            HashDeEjemplo(), "Certificado", "cache", 5, null, null, 1, 90, "Resultado servido desde caché documental.");

        auditoria.CosteEstimadoOcr.Should().BeNull();
        auditoria.CosteEstimado.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("hash-invalido")]
    public void Rechaza_un_hash_que_no_tenga_la_longitud_de_sha256(string hash)
    {
        var accion = () => AuditoriaExtraccionIa.Crear(hash, "Certificado", "anthropic", 100, null, null, 1, 80, null);

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Rechaza_un_codigo_de_proveedor_vacio()
    {
        var accion = () => AuditoriaExtraccionIa.Crear(HashDeEjemplo(), "Certificado", "   ", 100, null, null, 1, 80, null);

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Sin_documentoId_no_queda_ligada_a_ningun_documento()
    {
        var auditoria = AuditoriaExtraccionIa.Crear(HashDeEjemplo(), "Certificado", "anthropic", 100, null, null, 1, 80, null);

        auditoria.DocumentoId.Should().BeNull();
        auditoria.DecisionHumana.Should().BeNull();
    }

    [Fact]
    public void Registra_una_decision_automatica_sin_usuario_cuando_esta_ligada_a_un_documento()
    {
        var documentoId = Guid.NewGuid();
        var auditoria = AuditoriaExtraccionIa.Crear(HashDeEjemplo(), "Certificado", "anthropic", 100, null, null, 1, 95, null, documentoId);

        auditoria.RegistrarDecisionHumana(DecisionHumanaIa.AutomaticaSinRevision, usuarioId: null);

        auditoria.DecisionHumana.Should().Be(DecisionHumanaIa.AutomaticaSinRevision);
        auditoria.UsuarioDecisionId.Should().BeNull();
        auditoria.FechaDecisionUtc.Should().NotBeNull();
    }

    [Theory]
    [InlineData(DecisionHumanaIa.ConfirmadaManual)]
    [InlineData(DecisionHumanaIa.DescartadaManual)]
    public void Registra_una_decision_manual_con_el_usuario_que_la_tomo(DecisionHumanaIa decision)
    {
        var documentoId = Guid.NewGuid();
        var usuarioId = Guid.NewGuid();
        var auditoria = AuditoriaExtraccionIa.Crear(HashDeEjemplo(), "Certificado", "anthropic", 100, null, null, 1, 62, null, documentoId);

        auditoria.RegistrarDecisionHumana(decision, usuarioId);

        auditoria.DecisionHumana.Should().Be(decision);
        auditoria.UsuarioDecisionId.Should().Be(usuarioId);
    }

    [Fact]
    public void Rechaza_registrar_decision_sin_documento_ligado()
    {
        var auditoria = AuditoriaExtraccionIa.Crear(HashDeEjemplo(), "Certificado", "anthropic", 100, null, null, 1, 95, null);

        var accion = () => auditoria.RegistrarDecisionHumana(DecisionHumanaIa.AutomaticaSinRevision, null);

        accion.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Rechaza_una_decision_manual_sin_usuario()
    {
        var auditoria = AuditoriaExtraccionIa.Crear(HashDeEjemplo(), "Certificado", "anthropic", 100, null, null, 1, 62, null, Guid.NewGuid());

        var accion = () => auditoria.RegistrarDecisionHumana(DecisionHumanaIa.ConfirmadaManual, null);

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Rechaza_una_decision_automatica_con_usuario()
    {
        var auditoria = AuditoriaExtraccionIa.Crear(HashDeEjemplo(), "Certificado", "anthropic", 100, null, null, 1, 95, null, Guid.NewGuid());

        var accion = () => auditoria.RegistrarDecisionHumana(DecisionHumanaIa.AutomaticaSinRevision, Guid.NewGuid());

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Rechaza_registrar_una_segunda_decision_sobre_la_misma_auditoria()
    {
        var auditoria = AuditoriaExtraccionIa.Crear(HashDeEjemplo(), "Certificado", "anthropic", 100, null, null, 1, 62, null, Guid.NewGuid());
        auditoria.RegistrarDecisionHumana(DecisionHumanaIa.DescartadaManual, Guid.NewGuid());

        var accion = () => auditoria.RegistrarDecisionHumana(DecisionHumanaIa.ConfirmadaManual, Guid.NewGuid());

        accion.Should().Throw<InvalidOperationException>();
    }

    /// <summary>Lo que cuenta para los topes de lecturas: todo lo que se pagó o pudo pagarse.</summary>
    [Theory]
    [InlineData("anthropic", "anthropic", 0.02, true)]
    [InlineData("anthropic", null, null, true)]
    [InlineData("ninguno", "anthropic", 0.02, true)]
    [InlineData("ninguno", "anthropic", null, true)]
    [InlineData("ninguno", "anthropic", 0.0, false)]
    [InlineData("ninguno", null, null, false)]
    [InlineData("cache", null, 0.0, false)]
    public void Cuenta_como_lectura_lo_que_se_pago_o_pudo_pagarse(string proveedor, string? invocados, double? coste, bool cuenta)
    {
        var auditoria = AuditoriaExtraccionIa.Crear(
            HashDeEjemplo(), "Certificado", proveedor, 100, null, (decimal?)coste, 1, 0, null, proveedoresInvocados: invocados);

        AuditoriaExtraccionIa.CuentaComoLectura.Compile()(auditoria).Should().Be(cuenta);
    }

    [Fact]
    public void Una_reserva_cuenta_desde_que_se_hace_y_se_cierra_una_sola_vez()
    {
        var documentoId = Guid.NewGuid();
        var auditoria = AuditoriaExtraccionIa.Reservar(HashDeEjemplo(), "Certificado", documentoId);
        AuditoriaExtraccionIa.CuentaComoLectura.Compile()(auditoria).Should().BeTrue();

        auditoria.Completar(new DesenlaceLecturaIa("anthropic", 1200, 0.01m, 0.02m, 3, 92, "Página 2 ilegible.", "modelo", "peticion", "anthropic"));

        auditoria.Should().BeEquivalentTo(new
        {
            DocumentoId = documentoId,
            TipoEsperado = "Certificado",
            ProveedorCodigo = "anthropic",
            TiempoProcesamientoMs = 1200L,
            CosteEstimadoOcr = 0.01m,
            CosteEstimado = 0.02m,
            NumeroPaginas = 3,
            ConfianzaGeneral = 92,
            Incidencias = "Página 2 ilegible.",
            ModeloExacto = "modelo",
            RequestId = "peticion",
            ProveedoresInvocados = "anthropic",
        });
        auditoria.Invoking(a => a.Completar(new DesenlaceLecturaIa("ninguno", 1, null, 0m))).Should().Throw<InvalidOperationException>();
    }
}
