using CaeManager.Domain.Inbound.AccesoFisico;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.AccesoFisico;

/// <summary>
/// Invariantes y transiciones de la credencial de acceso físico (AF-02): nace Emitida en la serie 1, regenerar sube la serie
/// y solo desde Emitida, revocar y caducar son definitivos y el motivo es un enum cerrado. La base repite lo esencial con
/// los CHECK de CredencialesAcceso (CredencialesAccesoBajoRuntimeTests).
/// </summary>
public class CredencialAccesoTests
{
    private static readonly DateTime Ahora = new(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Usuario = Guid.NewGuid();

    private static CredencialAcceso.Sujeto Sujeto(string nombre = "Ana Pérez", string? documento = "12345678Z") =>
        new(Guid.NewGuid(), Guid.NewGuid(), nombre, documento);

    private static CredencialAcceso Emitida() => CredencialAcceso.Emitir(Sujeto(), Usuario, Ahora, serieAnterior: null);

    private static string? Consumir(CredencialAcceso credencial) =>
        ((CaeManager.Domain.Auditoria.IAccionAuditoriaPropia)credencial).ConsumirAccionAuditoria();

    [Fact]
    public void La_auditoria_protege_el_nombre_y_el_documento_de_identidad()
    {
        var auditoria = Assert.IsAssignableFrom<CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria>(Emitida());

        auditoria.PropiedadesSensiblesAuditoria.Should().BeEquivalentTo(["SujetoNombre", "SujetoDocumentoIdentidad"]);
    }

    [Fact]
    public void Emitir_lleva_su_accion_de_alta_y_ninguna_marca_de_modificacion()
    {
        var credencial = Emitida();

        ((CaeManager.Domain.Auditoria.IAccionAuditoriaAlta)credencial).AccionAuditoriaAlta
            .Should().Be(CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialEmitida);
        Consumir(credencial).Should().BeNull("la emisión es el alta: la marca de un solo uso es para regenerar y revocar");
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(1, 2)]
    [InlineData(4, 5)]
    public void Emitir_toma_la_serie_siguiente_a_la_anterior_y_la_primera_es_la_uno(int? serieAnterior, int esperada)
    {
        CredencialAcceso.Emitir(Sujeto(), Usuario, Ahora, serieAnterior).Serie.Should().Be(esperada);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void Emitir_rechaza_una_serie_anterior_que_no_existe_o_no_admite_siguiente(int serieAnterior)
    {
        var emitir = () => CredencialAcceso.Emitir(Sujeto(), Usuario, Ahora, serieAnterior);

        emitir.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Regenerar_pide_su_accion_de_auditoria_una_sola_vez()
    {
        var credencial = Emitida();

        credencial.Regenerar("Ana Pérez", "12345678Z", Usuario, Ahora.AddHours(1));

        Consumir(credencial).Should().Be(CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRegenerada);
        Consumir(credencial).Should().BeNull("la marca es de un solo uso");
    }

    [Fact]
    public void Revocar_pide_su_accion_de_auditoria_una_sola_vez()
    {
        var credencial = Emitida();

        credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, Usuario, Ahora.AddHours(1));

        Consumir(credencial).Should().Be(CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRevocada);
        Consumir(credencial).Should().BeNull("la marca es de un solo uso");
    }

    [Fact]
    public void Regenerar_y_caducar_antes_de_guardar_no_pierde_la_regeneracion()
    {
        var credencial = Emitida();
        credencial.Regenerar("Ana Pérez", null, Usuario, Ahora.AddHours(1));
        credencial.Caducar(Ahora.AddDays(1));

        Consumir(credencial).Should().Be(CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRegenerada);
        Consumir(credencial).Should().BeNull("caducar no deja acción propia");
    }

    [Fact]
    public void Regenerar_y_revocar_antes_de_guardar_conserva_las_dos_acciones_en_orden_una_sola_vez()
    {
        var credencial = Emitida();
        credencial.Regenerar("Ana Pérez", null, Usuario, Ahora.AddHours(1));
        credencial.Revocar(MotivoRevocacionCredencial.Otro, Usuario, Ahora.AddHours(2));

        Consumir(credencial).Should().Be(CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRegenerada);
        Consumir(credencial).Should().Be(CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRevocada);
        Consumir(credencial).Should().BeNull();
    }

    [Fact]
    public void Las_acciones_de_la_credencial_caben_en_la_columna_de_accion()
    {
        CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRegenerada.Length.Should().BeLessThanOrEqualTo(20);
        CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRevocada.Length.Should().BeLessThanOrEqualTo(20);
        CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialEmitida.Length.Should().BeLessThanOrEqualTo(20);
        CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialComprobada.Length.Should().BeLessThanOrEqualTo(20);
        CaeManager.Domain.Auditoria.RegistroAuditoria.AccionEntradaRegistrada.Length.Should().BeLessThanOrEqualTo(20);
        CaeManager.Domain.Auditoria.RegistroAuditoria.AccionSalidaRegistrada.Length.Should().BeLessThanOrEqualTo(20);
    }

    [Fact]
    public void Emitir_deja_la_credencial_emitida_en_la_serie_uno_con_la_instantanea_del_sujeto()
    {
        var sujeto = Sujeto("  Ana Pérez  ", " 12345678Z ");

        var credencial = CredencialAcceso.Emitir(sujeto, Usuario, Ahora, serieAnterior: null);

        credencial.Estado.Should().Be(EstadoCredencialAcceso.Emitida);
        credencial.Serie.Should().Be(1);
        credencial.TenantOrigenId.Should().Be(sujeto.TenantOrigenId);
        credencial.TrabajadorOrigenId.Should().Be(sujeto.TrabajadorOrigenId);
        credencial.SujetoNombre.Should().Be("Ana Pérez");
        credencial.SujetoDocumentoIdentidad.Should().Be("12345678Z");
        credencial.EmitidaPorUsuarioId.Should().Be(Usuario);
        credencial.EmitidaEnUtc.Should().Be(Ahora);
        credencial.MotivoRevocacion.Should().BeNull();
        credencial.RevocadaEnUtc.Should().BeNull();
    }

    [Fact]
    public void El_documento_de_identidad_es_opcional_y_un_vacio_se_guarda_como_nulo()
    {
        CredencialAcceso.Emitir(Sujeto(documento: "  "), Usuario, Ahora, serieAnterior: null).SujetoDocumentoIdentidad.Should().BeNull();
        CredencialAcceso.Emitir(Sujeto(documento: null), Usuario, Ahora, serieAnterior: null).SujetoDocumentoIdentidad.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Emitir_exige_el_nombre_del_sujeto(string nombre)
    {
        var emitir = () => CredencialAcceso.Emitir(Sujeto(nombre), Usuario, Ahora, serieAnterior: null);

        emitir.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Emitir_rechaza_ids_vacios_y_longitudes_excesivas()
    {
        var s = Sujeto();

        var sinTenant = () => CredencialAcceso.Emitir(s with { TenantOrigenId = Guid.Empty }, Usuario, Ahora, serieAnterior: null);
        var sinTrabajador = () => CredencialAcceso.Emitir(s with { TrabajadorOrigenId = Guid.Empty }, Usuario, Ahora, serieAnterior: null);
        var sinUsuario = () => CredencialAcceso.Emitir(s, Guid.Empty, Ahora, serieAnterior: null);
        var nombreLargo = () => CredencialAcceso.Emitir(
            s with { Nombre = new string('a', CredencialAcceso.LongitudMaximaSujetoNombre + 1) }, Usuario, Ahora, serieAnterior: null);
        var documentoLargo = () => CredencialAcceso.Emitir(
            s with { DocumentoIdentidad = new string('1', CredencialAcceso.LongitudMaximaDocumentoIdentidad + 1) }, Usuario, Ahora, serieAnterior: null);

        sinTenant.Should().Throw<ArgumentException>();
        sinTrabajador.Should().Throw<ArgumentException>();
        sinUsuario.Should().Throw<ArgumentException>();
        nombreLargo.Should().Throw<ArgumentException>();
        documentoLargo.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Regenerar_la_serie_maxima_no_cambia_la_instantanea_ni_marca_la_auditoria()
    {
        var credencial = CredencialAcceso.Emitir(Sujeto(), Usuario, Ahora, serieAnterior: int.MaxValue - 1);
        var antes = Instantanea(credencial);

        credencial.Invoking(c => c.Regenerar("Otro nombre", null, Guid.NewGuid(), Ahora.AddHours(1)))
            .Should().Throw<InvalidOperationException>();

        credencial.Serie.Should().Be(int.MaxValue);
        Instantanea(credencial).Should().Be(antes);
        Consumir(credencial).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ninguna_transicion_puede_preceder_a_la_serie_vigente(bool regenerada)
    {
        var credencial = Emitida();
        if (regenerada)
            credencial.Regenerar("Ana María", null, Usuario, Ahora.AddHours(1));
        var antes = Instantanea(credencial);
        var anterior = (credencial.RegeneradaEnUtc ?? credencial.EmitidaEnUtc).AddTicks(-1);

        credencial.Invoking(c => c.Regenerar("Otro nombre", "87654321X", Guid.NewGuid(), anterior))
            .Should().Throw<ArgumentException>();
        credencial.Invoking(c => c.Caducar(anterior)).Should().Throw<ArgumentException>();

        Instantanea(credencial).Should().Be(antes);
        Consumir(credencial).Should().Be(regenerada ? CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRegenerada : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Revocar_con_el_reloj_atrasado_no_falla_y_se_fecha_en_la_serie_vigente(bool regenerada)
    {
        var credencial = Emitida();
        if (regenerada)
            credencial.Regenerar("Ana María", null, Usuario, Ahora.AddHours(1));
        var serieVigenteDesde = credencial.RegeneradaEnUtc ?? credencial.EmitidaEnUtc;

        credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, Usuario, serieVigenteDesde.AddMinutes(-5));

        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada, "una credencial perdida se revoca siempre");
        credencial.RevocadaEnUtc.Should().Be(serieVigenteDesde);
        credencial.MotivoRevocacion.Should().Be(MotivoRevocacionCredencial.PerdidaOExtravio);
    }

    [Fact]
    public void Las_transiciones_admiten_el_mismo_instante_de_la_serie_vigente()
    {
        var revocada = Emitida();
        revocada.Regenerar("Ana", null, Usuario, Ahora);
        revocada.Revocar(MotivoRevocacionCredencial.Otro, Usuario, Ahora);
        revocada.RevocadaEnUtc.Should().Be(Ahora);

        var caducada = Emitida();
        caducada.Regenerar("Ana", null, Usuario, Ahora);
        caducada.Caducar(Ahora);
        caducada.CaducadaEnUtc.Should().Be(Ahora);
    }

    private static object Instantanea(CredencialAcceso credencial) => new
    {
        credencial.Estado,
        credencial.Serie,
        credencial.SujetoNombre,
        credencial.SujetoDocumentoIdentidad,
        credencial.EmitidaEnUtc,
        credencial.EmitidaPorUsuarioId,
        credencial.RegeneradaEnUtc,
        credencial.RegeneradaPorUsuarioId,
        credencial.MotivoRevocacion,
        credencial.RevocadaEnUtc,
        credencial.RevocadaPorUsuarioId,
        credencial.CaducadaEnUtc,
    };

    [Fact]
    public void Regenerar_sube_la_serie_y_trae_la_instantanea_al_dia_sin_cambiar_el_estado()
    {
        var credencial = Emitida();
        var otro = Guid.NewGuid();
        var luego = Ahora.AddHours(2);

        credencial.Regenerar("Ana María Pérez", null, otro, luego);
        credencial.Regenerar("Ana María Pérez", "87654321X", otro, luego.AddMinutes(1));

        credencial.Serie.Should().Be(3);
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Emitida);
        credencial.SujetoNombre.Should().Be("Ana María Pérez");
        credencial.SujetoDocumentoIdentidad.Should().Be("87654321X");
        credencial.RegeneradaPorUsuarioId.Should().Be(otro);
        credencial.RegeneradaEnUtc.Should().Be(luego.AddMinutes(1));
    }

    [Fact]
    public void Una_credencial_revocada_o_caducada_no_se_regenera_ni_se_reactiva()
    {
        var revocada = Emitida();
        revocada.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, Usuario, Ahora);
        var caducada = Emitida();
        caducada.Caducar(Ahora);

        foreach (var credencial in new[] { revocada, caducada })
        {
            var serie = credencial.Serie;
            var estado = credencial.Estado;

            ((Action)(() => credencial.Regenerar("Ana", null, Usuario, Ahora))).Should().Throw<InvalidOperationException>();
            ((Action)(() => credencial.Revocar(MotivoRevocacionCredencial.UsoIndebido, Usuario, Ahora))).Should().Throw<InvalidOperationException>();
            ((Action)(() => credencial.Caducar(Ahora))).Should().Throw<InvalidOperationException>();

            credencial.Serie.Should().Be(serie, "un intento rechazado no sube la serie");
            credencial.Estado.Should().Be(estado);
        }
    }

    [Fact]
    public void Revocar_guarda_el_motivo_cerrado_quien_y_cuando_y_no_toca_la_serie()
    {
        var credencial = Emitida();
        var revisor = Guid.NewGuid();
        var luego = Ahora.AddDays(1);

        credencial.Revocar(MotivoRevocacionCredencial.UsoIndebido, revisor, luego);

        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
        credencial.MotivoRevocacion.Should().Be(MotivoRevocacionCredencial.UsoIndebido);
        credencial.RevocadaPorUsuarioId.Should().Be(revisor);
        credencial.RevocadaEnUtc.Should().Be(luego);
        credencial.Serie.Should().Be(1);
    }

    [Fact]
    public void El_motivo_de_revocacion_es_un_enum_cerrado_y_un_valor_fuera_de_la_lista_se_rechaza()
    {
        var credencial = Emitida();

        var revocar = () => credencial.Revocar((MotivoRevocacionCredencial)99, Usuario, Ahora);

        revocar.Should().Throw<ArgumentException>();
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Emitida);
        typeof(CredencialAcceso).GetProperty(nameof(CredencialAcceso.MotivoRevocacion))!.PropertyType
            .Should().Be(typeof(MotivoRevocacionCredencial?), "nunca texto libre");
    }

    [Fact]
    public void Revocar_y_regenerar_exigen_usuario()
    {
        var credencial = Emitida();

        ((Action)(() => credencial.Revocar(MotivoRevocacionCredencial.Otro, Guid.Empty, Ahora))).Should().Throw<ArgumentException>();
        ((Action)(() => credencial.Regenerar("Ana", null, Guid.Empty, Ahora))).Should().Throw<ArgumentException>();
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Emitida);
        credencial.Serie.Should().Be(1);
    }

    [Fact]
    public void Caducar_deja_la_credencial_caducada_con_su_momento()
    {
        var credencial = Emitida();

        credencial.Caducar(Ahora.AddDays(30));

        credencial.Estado.Should().Be(EstadoCredencialAcceso.Caducada);
        credencial.CaducadaEnUtc.Should().Be(Ahora.AddDays(30));
        credencial.MotivoRevocacion.Should().BeNull();
    }

    /// <summary>
    /// Los valores del enum son los que el CHECK de la base admite, escritos tal cual: añadir un valor sin su CHECK deja una
    /// credencial que el dominio guarda y la base rechaza.
    /// </summary>
    [Fact]
    public void Los_valores_de_estado_y_de_motivo_son_los_que_admite_la_base()
    {
        Enum.GetNames<EstadoCredencialAcceso>().Should().BeEquivalentTo("Emitida", "Revocada", "Caducada");
        Enum.GetNames<MotivoRevocacionCredencial>().Should().BeEquivalentTo(
            "PerdidaOExtravio", "UsoIndebido", "FinDeLaRelacion", "Otro");
    }
}
