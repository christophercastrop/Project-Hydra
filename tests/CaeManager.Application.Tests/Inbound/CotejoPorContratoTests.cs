using System.Security.Cryptography;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound;

public class CotejoPorContratoTests
{
    private readonly Guid _tce = Guid.NewGuid(), _tec = Guid.NewGuid(), _contrato = Guid.NewGuid();
    private readonly DateTime _ahora = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);
    private readonly TipoDocumento _tipo = new("Certificado TGSS", null, false, 1, AmbitoAplicacion.Empresa,
        sensibilidad: SensibilidadDocumental.SinDatosPersonales);

    public CotejoPorContratoTests()
    {
        Sellar(_tipo, _tce);
        _tipo.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.CorrienteTgss);
    }

    private static void Sellar(EntidadConTenant entidad, Guid id) =>
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, id);

    private RequisitoEnCapa Capa(int meses, string? criterio = null, int? desfase = null)
    {
        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
        var requisito = plantilla.AnadirRequisito(_tipo, null, new(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.Fija, meses, null, true, criterio, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec)
        {
            PeriodoLiquidacionSombra = new(_tipo.PerfilDocumentoOficial, desfase)
        });
        Sellar(requisito, _tce);
        return new(requisito, TipoPlantillaRequisitos.DeCentro);
    }

    private readonly Guid _documento = Guid.NewGuid();

    private (ObservacionValidacionInbound Observacion, MotivoCotejoSombra Motivo)? Medir(params RequisitoEnCapa[] capas)
    {
        var original = new VeredictoInbound.Objeto(_contrato, _tec, _documento, new string('b', 64), _tipo.Id,
            new DateOnly(2026, 11, 1), null);
        var lectura = new LecturaOficialSombra(_tec, _documento, original.HuellaOriginalSha256!, _tipo.PerfilDocumentoOficial,
            _ahora.AddDays(-1), NivelConfianzaDocumental.FirmaValida, ResultadoCotejoDocumentoOficial.Coincide,
            original.FechaEmision, null);
        return CotejoOficialSombraInbound.ParaEmpresa(_tce, original, Exigencias(capas), "ES", lectura, _ahora);
    }

    private ExigenciasDelCentro Exigencias(params RequisitoEnCapa[] capas) =>
        new(
            new Dictionary<Guid, IReadOnlyList<RequisitoEnCapa>> { [_contrato] = capas },
            Array.Empty<ExcepcionRequisito>().ToLookup(x => x.ContratoAccesoId),
            Array.Empty<EquivalenciaDocumental>().ToLookup(x => x.RequisitoId),
            Array.Empty<AjusteRequisitoContrato>().ToLookup(x => x.ContratoAccesoId),
            new Dictionary<Guid, TipoDocumento> { [_tipo.Id] = _tipo }, DiaDeNegocio.De(_ahora));

    [Theory]
    [InlineData("original", MotivoCotejoSombra.Coincidencia)]
    [InlineData("otra huella", MotivoCotejoSombra.OtroOriginal)]
    [InlineData("otro perfil", MotivoCotejoSombra.PerfilNoCompatible)]
    [InlineData("sin fecha confirmada", MotivoCotejoSombra.CriteriosPendientes)]
    [InlineData("ambiguo", null)]
    [InlineData("autorrevisión", null)]
    [InlineData("cambio de archivo", null)]
    [InlineData("cambio de fecha", null)]
    [InlineData("otra carpeta", null)]
    [InlineData("análisis anterior", null)]
    [InlineData("trabajador", null)]
    [InlineData("solo conclusión", null)]
    public void La_apertura_conserva_la_correspondencia_de_la_cola_y_la_huella_independiente_del_original(
        string caso, MotivoCotejoSombra? esperado)
    {
        var tipo = new TipoValidacionInbound(_tipo.Id, _tipo.Nombre, AmbitoAplicacion.Empresa, false);
        var segundo = tipo with
        {
            Id = Guid.NewGuid(),
            AmbitoAplicacion = caso == "ambiguo" ? AmbitoAplicacion.Empresa : AmbitoAplicacion.Trabajador
        };
        var catalogo = new CatalogoValidacionInbound([tipo, segundo]);
        var fecha = new DateOnly(2026, 11, 1);
        var listado = new DocumentoInboundDto(_documento, caso == "trabajador" ? Guid.NewGuid() : null,
            null, null, null, " certificado tgss ", fecha, null,
            caso == "sin fecha confirmada" ? EstadoVigenciaDocumento.SinConfirmar : EstadoVigenciaDocumento.NoCaduca,
            false, caso == "autorrevisión", _ahora.AddDays(-2));
        var carpeta = caso == "otra carpeta" ? _tce : _tec;
        var archivo = new ArchivoInboundDto(_documento, _tec, $"{carpeta:N}/original.pdf", caso == "solo conclusión");
        var bloqueo = new FechasDocumentoOriginalBloqueado(caso == "cambio de fecha" ? fecha.AddDays(1) : fecha,
            null, caso != "cambio de archivo");
        var huella = Convert.ToHexStringLower(SHA256.HashData("original"u8));
        var lectura = new LecturaOficialSombra(_tec, _documento, caso == "otra huella" ? new string('b', 64) : huella,
            caso == "otro perfil" ? PerfilDocumentoOficial.Ita : _tipo.PerfilDocumentoOficial,
            _ahora.AddDays(caso == "análisis anterior" ? -3 : -1), NivelConfianzaDocumental.FirmaValida,
            ResultadoCotejoDocumentoOficial.Coincide, fecha, null);
        var fila = CotejoOficialSombraInbound.Preparar(_tce, _contrato, _tec, listado, archivo, bloqueo, "original"u8,
            catalogo, Exigencias(Capa(3)), "ES", lectura, _ahora);
        if (esperado is null)
        {
            fila.Should().BeNull();
            return;
        }

        fila!.Motivo.Should().Be(esperado.Value);
        fila.HuellaOriginalSha256.Should().Be(huella);
        fila.TipoDocumentoId.Should().Be(_tipo.Id);
        fila.OcultaAlGestorCae.Should().BeTrue();
        fila.VersionReglas.Should().StartWith("experimental-sello-2/");
        fila.Propuesta.Should().Be(esperado == MotivoCotejoSombra.Coincidencia
            ? PropuestaValidacionInbound.Validar : PropuestaValidacionInbound.Abstenerse);
    }

    [Fact]
    public void El_periodo_de_liquidacion_se_conserva_al_editar_y_se_puede_retirar_expresamente()
    {
        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
        var atributos = new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 6, null,
            true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        var inicial = atributos with { PeriodoLiquidacionSombra = new(PerfilDocumentoOficial.Rnt, 1) };
        FluentActions.Invoking(() => plantilla.AnadirRequisito(_tipo, null, inicial)).Should().Throw<ArgumentException>();
        _tipo.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.Rnt);
        var requisito = plantilla.AnadirRequisito(_tipo, null, inicial);
        plantilla.EditarRequisito(requisito.Id, _tipo, null, atributos);
        requisito.MesesAtrasLiquidacionSombra.Should().Be(1);
        foreach (var invalido in new[] { -1, 121 })
        {
            FluentActions.Invoking(() => plantilla.EditarRequisito(requisito.Id, _tipo, null,
                atributos with { PeriodoLiquidacionSombra = new(PerfilDocumentoOficial.Rnt, invalido) })).Should().Throw<ArgumentException>();
            requisito.MesesAtrasLiquidacionSombra.Should().Be(1);
        }
        _tipo.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.Ita);
        plantilla.EditarRequisito(requisito.Id, _tipo, null, atributos);
        requisito.PerfilLiquidacionSombra.Should().Be(PerfilDocumentoOficial.Rnt);
        plantilla.EditarRequisito(requisito.Id, _tipo, null, atributos with { PeriodoLiquidacionSombra = new(PerfilDocumentoOficial.Rnt, null) });
        requisito.MesesAtrasLiquidacionSombra.Should().BeNull();
    }

    [Theory]
    [InlineData("mes")]
    [InlineData("criterio")]
    [InlineData("sin cambio")]
    public void Una_sola_apertura_se_coteja_con_el_requisito_efectivo_al_decidir(string caso)
    {
        _tipo.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.Rnt);
        var capa = Capa(4, desfase: 1);
        var apertura = Medir(capa)!.Value.Observacion;
        var ahora = caso == "mes" ? _ahora.AddMonths(1) : _ahora.AddMinutes(1);
        var vigente = caso == "criterio" ? Capa(4, "Revisar el justificante", 1) : capa;
        var criterio = CotejoOficialSombraInbound.CriterioAlDecidir(_tce, apertura.Original, Exigencias(vigente), "ES", ahora);
        var decision = VeredictoInbound.Validar(apertura.Original, ViaVeredictoInbound.Manual, Guid.NewGuid(), ahora, criterio);
        Sellar(decision, _tce);
        decision.Materializar(Guid.NewGuid(), ahora.AddMinutes(1));
        var resultado = MedicionSombraInbound.Calcular(_tce, [apertura], [decision]).Single();
        resultado.NoComparablesPorMotivo.GetValueOrDefault(MotivoExclusionSombra.CriterioOficialAmbiguo)
            .Should().Be(caso == "sin cambio" ? 0 : 1);
        resultado.RevisionPorVia.Values.Sum(v => v.Decisiones).Should().Be(caso == "sin cambio" ? 1 : 0);
    }

    [Theory]
    [InlineData(PerfilDocumentoOficial.Rnt)]
    [InlineData(PerfilDocumentoOficial.Rlc)]
    public void El_mes_lo_fija_el_Tenant_TCE_y_cambia_a_medianoche_en_Madrid(PerfilDocumentoOficial perfil)
    {
        _tipo.EstablecerPerfilDocumentoOficial(perfil);
        var fecha = new DateOnly(2026, 12, 1);
        var original = new VeredictoInbound.Objeto(_contrato, _tec, _documento, new string('b', 64), _tipo.Id, fecha, null);
        var enero = new DateTime(2026, 12, 31, 23, 0, 0, DateTimeKind.Utc);
        var lectura = new LecturaOficialSombra(_tec, _documento, original.HuellaOriginalSha256!, perfil,
            enero.AddDays(-1), NivelConfianzaDocumental.FirmaValida, ResultadoCotejoDocumentoOficial.Coincide, fecha, "2026-12");
        MotivoCotejoSombra Evaluar(DateTime instante, params RequisitoEnCapa[] capas) =>
            CotejoOficialSombraInbound.ParaEmpresa(_tce, original, Exigencias(capas), "ES", lectura, instante)!.Value.Motivo;
        var anterior = Capa(4, desfase: 1);
        Evaluar(enero, anterior).Should().Be(MotivoCotejoSombra.Coincidencia);
        Evaluar(enero.AddSeconds(-1), anterior).Should().Be(MotivoCotejoSombra.PeriodoNoCoincidente);
        Evaluar(enero.AddSeconds(-1), Capa(3, desfase: 0)).Should().Be(MotivoCotejoSombra.Coincidencia);
        Evaluar(enero, Capa(4)).Should().Be(MotivoCotejoSombra.PeriodoNoCoincidente);
        Evaluar(enero, anterior, Capa(3)).Should().Be(MotivoCotejoSombra.PeriodoNoCoincidente);
        Evaluar(enero, anterior, Capa(3, desfase: 2)).Should().Be(MotivoCotejoSombra.PeriodoNoCoincidente);
        Evaluar(enero, anterior, Capa(3, desfase: 1)).Should().Be(MotivoCotejoSombra.Coincidencia);
        Evaluar(enero, Capa(3, "Comprobar el justificante", 1)).Should().Be(MotivoCotejoSombra.CriteriosPendientes);

        var febrero = enero.AddMonths(1);
        var primera = CotejoOficialSombraInbound.ParaEmpresa(_tce, original, Exigencias(anterior), "ES", lectura, enero)!.Value;
        var segunda = CotejoOficialSombraInbound.ParaEmpresa(_tce, original, Exigencias(Capa(4, desfase: 2)), "ES", lectura, febrero)!.Value;
        segunda.Motivo.Should().Be(MotivoCotejoSombra.Coincidencia);
        segunda.Observacion.Metodo.Should().NotBe(primera.Observacion.Metodo, "el mismo diciembre se exigió bajo dos reglas distintas");

        var otro = perfil == PerfilDocumentoOficial.Rnt ? PerfilDocumentoOficial.Rlc : PerfilDocumentoOficial.Rnt;
        _tipo.EstablecerPerfilDocumentoOficial(otro);
        var cambiado = CotejoOficialSombraInbound.ParaEmpresa(_tce, original, Exigencias(anterior), "ES",
            lectura with { Perfil = otro }, enero)!.Value;
        cambiado.Motivo.Should().Be(MotivoCotejoSombra.PeriodoNoCoincidente);
        cambiado.Observacion.Propuesta.Should().Be(PropuestaValidacionInbound.Abstenerse);
    }

    [Fact]
    public void La_hipotesis_del_sello_se_mide_aparte_del_emisor_confirmado_y_del_mes_exigido()
    {
        var fecha = new DateOnly(2026, 11, 1);
        var original = new VeredictoInbound.Objeto(_contrato, _tec, _documento, new string('b', 64), _tipo.Id, fecha, null);
        var lectura = new LecturaOficialSombra(_tec, _documento, original.HuellaOriginalSha256!, PerfilDocumentoOficial.Rlc,
            _ahora.AddDays(-1), NivelConfianzaDocumental.FirmaValida, ResultadoCotejoDocumentoOficial.Coincide, fecha, "2026-11");
        MetodoValidacionInbound Metodo(LecturaOficialSombra datos, DateOnly mes) =>
            CotejoOficialSombraInbound.Comparar(_tce, original, datos.Perfil, datos, _ahora, "v1", true, mes).Observacion.Metodo;
        var sello = Metodo(lectura, fecha);
        sello.VersionReglas.Should().StartWith("experimental-sello-2/Rlc/2026-11/");
        Metodo(lectura, fecha.AddDays(10)).Should().Be(sello);
        Metodo(lectura, fecha.AddMonths(1)).Should().NotBe(sello);
        Metodo(lectura with { Confianza = NivelConfianzaDocumental.VerificadoOficialmente }, fecha)
            .VersionReglas.Should().StartWith("emisor-confirmado-2/");
    }

    [Fact]
    public void Las_capas_ordenadas_de_otro_modo_o_repetidas_conservan_la_misma_muestra()
    {
        var fila = Medir(Capa(3), Capa(2))!.Value;
        fila.Motivo.Should().Be(MotivoCotejoSombra.Coincidencia);
        Medir(Capa(2), Capa(3), Capa(2)).Should().Be(fila);
        Medir(Capa(3))!.Value.Observacion.Metodo.Should().NotBe(fila.Observacion.Metodo);
    }

    [Fact]
    public void Un_solo_nivel_caducado_o_con_condiciones_manuales_impide_proponer_validar()
    {
        var caducado = Medir(Capa(3), Capa(1))!.Value;
        caducado.Observacion.Propuesta.Should().Be(PropuestaValidacionInbound.Abstenerse);
        var manual = Medir(Capa(3, "Criterio reservado"))!.Value;
        manual.Motivo.Should().Be(MotivoCotejoSombra.CriteriosPendientes);
        manual.Observacion.Metodo.VersionReglas.Should().NotContain("reservado");
        Medir(Capa(3, "Otro criterio"))!.Value.Observacion.Metodo.Should().NotBe(manual.Observacion.Metodo);
    }

    [Fact]
    public void No_se_mide_sin_pedido_ni_con_plantilla_o_tipo_de_otro_tenant()
    {
        Medir().Should().BeNull();
        var ajena = Capa(2);
        Sellar(ajena.Requisito, _tec);
        Medir(ajena).Should().BeNull();
        var propia = Capa(2);
        Sellar(_tipo, _tec);
        Medir(propia).Should().BeNull();
    }
}
