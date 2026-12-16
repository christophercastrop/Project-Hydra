using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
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

    private RequisitoEnCapa Capa(int meses, string? criterio = null)
    {
        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
        var requisito = plantilla.AnadirRequisito(_tipo, null, new(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.Fija, meses, null, true, criterio, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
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
        var exigencias = new ExigenciasDelCentro(
            new Dictionary<Guid, IReadOnlyList<RequisitoEnCapa>> { [_contrato] = capas },
            Array.Empty<ExcepcionRequisito>().ToLookup(x => x.ContratoAccesoId),
            Array.Empty<EquivalenciaDocumental>().ToLookup(x => x.RequisitoId),
            Array.Empty<AjusteRequisitoContrato>().ToLookup(x => x.ContratoAccesoId),
            new Dictionary<Guid, TipoDocumento> { [_tipo.Id] = _tipo }, DiaDeNegocio.De(_ahora));
        return CotejoOficialSombraInbound.ParaEmpresa(_tce, original, exigencias, "ES", lectura, _ahora);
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
