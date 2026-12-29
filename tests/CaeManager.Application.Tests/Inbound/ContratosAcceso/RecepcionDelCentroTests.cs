using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// <see cref="RecepcionDelCentro"/>, con los dobles de <see cref="EvidenciasInboundTests"/>: la baja del Centro cierra la entrada
/// de originales y decisiones, y lo ya decidido se termina de aplicar.
/// </summary>
public partial class EvidenciasInboundTests
{
    private void DarDeBajaElCentro() => _contratos.CentrosDeBaja.Add(_contrato.CentroId);

    private Task<IReadOnlyList<DocumentoInboundDto>?> DocumentosDelContratoAsync() =>
        new ObtenerDocumentosInboundQueryHandler(_contratos, Alcance(_cliente), Gestor(), _lector, new AutorizacionInboundQuePermite(),
            new EvidenciasQueryContextFalso(_repositorio.Agregadas), new VeredictosQueryContextFalso(_veredictos.Lista))
            .Handle(new(_contrato.Id), CancellationToken.None);

    private async Task<bool> SeAbreAsync(Guid documento, bool paraValidar)
    {
        var evidencias = new EvidenciasQueryContextFalso(_repositorio.Agregadas);
        var veredictos = new VeredictosQueryContextFalso(_veredictos.Lista);
        return (paraValidar
            ? await new ObtenerArchivoParaValidarInboundQueryHandler(_contratos, Alcance(_cliente), Gestor(), _lector, _originales,
                new AutorizacionInboundQuePermite(), evidencias, veredictos).Handle(new(_contrato.Id, documento), CancellationToken.None)
            : await new ObtenerArchivoInboundQueryHandler(_contratos, Alcance(_cliente), Gestor(), _lector, _originales,
                new AutorizacionInboundQuePermite(), evidencias, veredictos).Handle(new(_contrato.Id, documento), CancellationToken.None)) is not null;
    }

    private void ComprobarQueNoSeGuardaNada()
    {
        _veredictos.Lista.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_sus_originales_no_salen_en_la_cola_ni_se_piden_y_al_restaurarlo_vuelven()
    {
        var antes = await Cola().Handle(new(), CancellationToken.None);
        antes.Should().NotBeEmpty();
        _lector.ContratosLeidos.Clear();
        DarDeBajaElCentro();

        (await Cola().Handle(new(), CancellationToken.None)).Should().BeEmpty();
        _lector.ContratosLeidos.Should().BeEmpty("pedir el listado deja una traza en el Tenant de la Empresa contratista");

        _contratos.CentrosDeBaja.Clear();
        (await Cola().Handle(new(), CancellationToken.None)).Select(d => d.DocumentoOrigenId)
            .Should().BeEquivalentTo(antes.Select(d => d.DocumentoOrigenId));
    }

    [Fact]
    public async Task La_baja_de_un_Centro_no_cambia_la_cola_ni_la_decision_del_mismo_original_en_otro_Centro()
    {
        var otro = OtroCentro().Id;
        DarDeBajaElCentro();

        (await Cola().Handle(new(), CancellationToken.None)).Should().NotBeEmpty().And.OnlyContain(d => d.ContratoAccesoId == otro);
        _lector.ContratosLeidos.Should().OnlyContain(id => id == otro);
        (await RegistrarVeredicto().Handle(ComandoVeredicto() with { ContratoAccesoId = otro }, CancellationToken.None)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Una_baja_durante_la_lectura_de_la_cola_no_entrega_sus_originales()
    {
        _lector.AlListar = DarDeBajaElCentro;

        (await Cola().Handle(new(), CancellationToken.None)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_Centro_de_baja_no_se_admite_una_decision_nueva(bool alGuardar)
    {
        // La baja llega antes de empezar, o entre preparar la decisión y guardarla.
        if (alGuardar)
            _serializacionFechas.AntesDeBloquear = DarDeBajaElCentro;
        else
            DarDeBajaElCentro();

        (await RegistrarVeredicto().Handle(ComandoVeredicto(), CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);

        ComprobarQueNoSeGuardaNada();
        if (!alGuardar)
            _lector.Llamadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_Centro_de_baja_no_se_admite_un_registro_firme(bool alGuardar)
    {
        if (alGuardar)
            _serializacionFechas.AntesDeBloquear = DarDeBajaElCentro;
        else
            DarDeBajaElCentro();

        (await Registrar().Handle(Comando(), CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);

        _repositorio.Agregadas.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
        if (!alGuardar)
            _lector.Llamadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_lote_con_un_Centro_de_baja_no_guarda_ninguna_de_sus_decisiones(bool alGuardar)
    {
        var otro = OtroCentro();
        var lote = await ProponerAsync(otro.Id);
        void Baja() => _contratos.CentrosDeBaja.Add(otro.CentroId);
        if (alGuardar)
            _serializacionFechas.AntesDeBloquear = Baja;
        else
            Baja();

        (await RegistroLote().Handle(lote, CancellationToken.None)).EsFallido.Should().BeTrue();

        ComprobarQueNoSeGuardaNada();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_veredicto_anterior_a_la_baja_del_Centro_se_aplica(bool rechaza)
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-30),
            rechazo: rechaza ? new(CausaRechazoEvidenciaInbound.Incompleto, "Falta un anexo.") : null);
        DarDeBajaElCentro();

        (await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None)).Valor.Should().Be(1);

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        _repositorio.Agregadas.Should().ContainSingle().Which.DocumentoOrigenId.Should().Be(_documento);
    }

    [Fact]
    public async Task Un_veredicto_anterior_a_la_baja_del_Centro_se_puede_deshacer_en_su_plazo()
    {
        var veredicto = VeredictoEnVentana(Ahora);
        DarDeBajaElCentro();

        (await Deshacer(Ahora.AddSeconds(5)).Handle(new(veredicto.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Deshecho);
        (await RegistrarVeredicto(new RelojFijo(Ahora.AddSeconds(6))).Handle(ComandoVeredicto(), CancellationToken.None)).Error
            .Should().Be(EvidenciaInboundErrores.NoEncontrada, "deshecha la decisión, otra sería nueva");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_Centro_de_baja_solo_se_listan_y_se_abren_los_originales_decididos(bool paraValidar)
    {
        var sinDecidir = Documento(Guid.NewGuid(), soloConclusion: false);
        _lector.Documentos.Add(sinDecidir);
        (await SeAbreAsync(sinDecidir.DocumentoId, paraValidar)).Should().BeTrue();
        (await SeAbreAsync(_documento, paraValidar)).Should().BeTrue();
        DarDeBajaElCentro();
        _lector.Llamadas.Clear();
        _originales.Aperturas.Clear();

        (await SeAbreAsync(_documento, paraValidar)).Should().BeFalse();
        (await DocumentosDelContratoAsync()).Should().BeEmpty();
        _lector.Llamadas.Should().NotContain(["Archivo", "Documentos"]);
        _originales.Aperturas.Should().BeEmpty();

        // En ventana y, después, con su evidencia: el mismo original se sigue consultando.
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-30));
        await ComprobarSoloElDecididoAsync();
        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        await ComprobarSoloElDecididoAsync();

        async Task ComprobarSoloElDecididoAsync()
        {
            (await DocumentosDelContratoAsync())!.Select(d => d.DocumentoId).Should().Equal(_documento);
            (await SeAbreAsync(_documento, paraValidar)).Should().BeTrue();
            (await SeAbreAsync(sinDecidir.DocumentoId, paraValidar)).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_una_decision_deshecha_no_mantiene_abierto_su_original()
    {
        VeredictoEnVentana(Ahora).Deshacer(_gestor, Ahora.AddSeconds(5).UtcDateTime);
        DarDeBajaElCentro();

        (await SeAbreAsync(_documento, paraValidar: true)).Should().BeFalse();
        (await DocumentosDelContratoAsync()).Should().BeEmpty();
    }
}
