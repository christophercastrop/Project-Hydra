using CaeManager.Application.Documentos.Commands.ConfirmarVigenciaAcreditacion;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionAceptada;
using CaeManager.Application.Documentos.Commands.RestaurarAnotacionAcreditacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// «Deshacer» tras anotar la vigencia (ficha 09). El recibo que devuelve la anotación
/// (valor previo + versión) es lo único que alimenta la restauración: estos tests
/// recorren la cadena completa anotación → recibo → restauración.
/// </summary>
public class RestaurarAnotacionAcreditacionCommandHandlerTests
{
    private static readonly VigenciaEnPlataforma Nueva = VigenciaEnPlataforma.VenceEl(new DateOnly(2027, 3, 14));

    private sealed class Mundo
    {
        public Documento Documento { get; } = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        public AcreditacionDocumentoPlataforma Acreditacion { get; }
        public UnitOfWorkFalso UnitOfWork { get; } = new();
        private readonly DocumentoRepositorioFalso _documentos = new();
        private readonly AcreditacionDocumentoPlataformaRepositorioFalso _acreditaciones = new();
        private readonly AlcanceDatosServiceFalso _alcance;

        public Mundo(bool dentroDeAlcance = true)
        {
            Acreditacion = new AcreditacionDocumentoPlataforma(Documento.Id, Guid.NewGuid());
            _documentos.Agregar(Documento);
            _acreditaciones.Agregar(Acreditacion);
            // Sin alcance total y sin el Trabajador del Documento entre los visibles, el Documento queda fuera.
            _alcance = dentroDeAlcance
                ? new AlcanceDatosServiceFalso()
                : new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [Guid.NewGuid()]);
        }

        public MarcarAcreditacionAceptadaCommandHandler Aceptar() =>
            new(_acreditaciones, _documentos, _alcance, new ProyectosQueryContextFalso(), new CentrosQueryContextFalso(), UnitOfWork);

        public ConfirmarVigenciaAcreditacionCommandHandler SoloVigencia() =>
            new(_acreditaciones, _documentos, _alcance, new ProyectosQueryContextFalso(), new CentrosQueryContextFalso(), UnitOfWork);

        public RestaurarAnotacionAcreditacionCommandHandler Restaurar() =>
            new(_acreditaciones, _documentos, _alcance, new ProyectosQueryContextFalso(), new CentrosQueryContextFalso(), UnitOfWork);
    }

    [Fact]
    public async Task Marcar_aceptado_devuelve_el_valor_previo_y_la_version_resultante()
    {
        var m = new Mundo();
        m.Acreditacion.MarcarSubida();

        var r = await m.Aceptar().Handle(new MarcarAcreditacionAceptadaCommand(m.Acreditacion.Id, Nueva, m.Acreditacion.Version), CancellationToken.None);

        r.EsExitoso.Should().BeTrue();
        r.Valor.EstadoPrevio.Should().Be(EstadoAcreditacion.Subida);
        r.Valor.VigenciaPrevia.Should().Be(VigenciaEnPlataforma.SinConfirmar);
        r.Valor.VersionResultante.Should().Be(m.Acreditacion.Version);
    }

    [Fact]
    public async Task Deshacer_devuelve_el_estado_y_la_vigencia_exactos_incluido_sin_confirmar()
    {
        var m = new Mundo();
        m.Acreditacion.MarcarSubida();
        var recibo = (await m.Aceptar().Handle(new MarcarAcreditacionAceptadaCommand(m.Acreditacion.Id, Nueva, m.Acreditacion.Version), CancellationToken.None)).Valor;

        var r = await m.Restaurar().Handle(
            new RestaurarAnotacionAcreditacionCommand(recibo.AcreditacionId, recibo.EstadoPrevio, recibo.VigenciaPrevia, recibo.VersionResultante),
            CancellationToken.None);

        r.EsExitoso.Should().BeTrue();
        m.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Subida);
        m.Acreditacion.Vigencia.Should().Be(VigenciaEnPlataforma.SinConfirmar, "Sin confirmar no es lo mismo que anotada");
    }

    [Fact]
    public async Task Deshacer_una_vigencia_corregida_devuelve_la_que_el_gestor_habia_confirmado_a_mano()
    {
        var m = new Mundo();
        m.Acreditacion.MarcarAceptada(VigenciaEnPlataforma.NoVenceAqui);
        var recibo = (await m.SoloVigencia().Handle(new ConfirmarVigenciaAcreditacionCommand(m.Acreditacion.Id, Nueva, m.Acreditacion.Version), CancellationToken.None)).Valor;

        var r = await m.Restaurar().Handle(
            new RestaurarAnotacionAcreditacionCommand(recibo.AcreditacionId, recibo.EstadoPrevio, recibo.VigenciaPrevia, recibo.VersionResultante),
            CancellationToken.None);

        r.EsExitoso.Should().BeTrue();
        m.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Aceptada);
        m.Acreditacion.Vigencia.Should().Be(VigenciaEnPlataforma.NoVenceAqui);
    }

    [Fact]
    public async Task Anotar_la_vigencia_de_una_que_la_plataforma_no_pide_falla_y_no_escribe()
    {
        // Pantalla vieja: se abrió validada y, entretanto, alguien marcó «Esta plataforma no lo pide». Una fecha pasada la
        // pondría en rojo por un documento que nadie exige.
        var m = new Mundo();
        m.Acreditacion.MarcarNoRequerida();

        var r = await m.SoloVigencia().Handle(
            new ConfirmarVigenciaAcreditacionCommand(m.Acreditacion.Id, VigenciaEnPlataforma.VenceEl(new DateOnly(2020, 1, 1)), m.Acreditacion.Version),
            CancellationToken.None);

        r.EsFallido.Should().BeTrue();
        r.Error.Codigo.Should().Be("Acreditacion.NoRequerida");
        m.Acreditacion.Vigencia.EstaSinConfirmar.Should().BeTrue();
        m.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Fila No requerida anterior a la invariante «sin vigencia»: conserva una fecha pasada.</summary>
    private static readonly VigenciaEnPlataforma Historica = VigenciaEnPlataforma.VenceEl(new DateOnly(2020, 1, 1));

    private static void HacerNoRequeridaHistorica(AcreditacionDocumentoPlataforma acreditacion)
    {
        acreditacion.MarcarAceptada(Historica);
        typeof(AcreditacionDocumentoPlataforma).GetProperty(nameof(AcreditacionDocumentoPlataforma.Estado))!
            .SetValue(acreditacion, EstadoAcreditacion.NoRequerida);
    }

    [Fact]
    public async Task Sobre_una_no_requerida_historica_con_fecha_anotar_vigencia_falla_limpio_y_no_escribe()
    {
        var m = new Mundo();
        HacerNoRequeridaHistorica(m.Acreditacion);

        var r = await m.SoloVigencia().Handle(new ConfirmarVigenciaAcreditacionCommand(m.Acreditacion.Id, Nueva, m.Acreditacion.Version), CancellationToken.None);

        r.Error.Codigo.Should().Be("Acreditacion.NoRequerida");
        m.Acreditacion.Vigencia.Should().Be(Historica, "no se escribe nada");
        m.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Deshacer_marcar_validado_sobre_una_no_requerida_historica_vuelve_a_no_requerida_sin_su_fecha()
    {
        var m = new Mundo();
        HacerNoRequeridaHistorica(m.Acreditacion);
        var recibo = (await m.Aceptar().Handle(new MarcarAcreditacionAceptadaCommand(m.Acreditacion.Id, Nueva, m.Acreditacion.Version), CancellationToken.None)).Valor;
        recibo.VigenciaPrevia.Should().Be(Historica, "precondición: el recibo trae la fecha histórica");

        var r = await m.Restaurar().Handle(
            new RestaurarAnotacionAcreditacionCommand(recibo.AcreditacionId, recibo.EstadoPrevio, recibo.VigenciaPrevia, recibo.VersionResultante),
            CancellationToken.None);

        r.EsExitoso.Should().BeTrue("«Deshacer» no queda roto en esas filas");
        m.Acreditacion.Estado.Should().Be(EstadoAcreditacion.NoRequerida);
        m.Acreditacion.Vigencia.EstaSinConfirmar.Should().BeTrue("la fecha de un documento que no se pide no vuelve");

        // Segundo Deshacer con el mismo recibo (doble clic, otra pestaña): idempotente, aunque el recibo traiga la fecha.
        var guardados = m.UnitOfWork.VecesGuardado;
        var otra = await m.Restaurar().Handle(
            new RestaurarAnotacionAcreditacionCommand(recibo.AcreditacionId, recibo.EstadoPrevio, recibo.VigenciaPrevia, Guid.NewGuid()),
            CancellationToken.None);
        otra.EsExitoso.Should().BeTrue();
        m.UnitOfWork.VecesGuardado.Should().Be(guardados, "no escribe otra vez");
    }

    [Fact]
    public async Task Rechaza_si_la_acreditacion_cambio_desde_la_anotacion_y_no_escribe()
    {
        var m = new Mundo();
        m.Acreditacion.MarcarSubida();
        var recibo = (await m.Aceptar().Handle(new MarcarAcreditacionAceptadaCommand(m.Acreditacion.Id, Nueva, m.Acreditacion.Version), CancellationToken.None)).Valor;
        var guardadosAntes = m.UnitOfWork.VecesGuardado;

        var r = await m.Restaurar().Handle(
            new RestaurarAnotacionAcreditacionCommand(recibo.AcreditacionId, recibo.EstadoPrevio, recibo.VigenciaPrevia, Guid.NewGuid()),
            CancellationToken.None);

        r.EsFallido.Should().BeTrue();
        r.Error.Codigo.Should().Be("Concurrencia.Conflicto");
        r.Error.Mensaje.Should().Contain("a mano", "el mensaje dice qué hacer");
        m.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Aceptada);
        m.Acreditacion.Vigencia.Should().Be(Nueva);
        m.UnitOfWork.VecesGuardado.Should().Be(guardadosAntes);
    }

    [Fact]
    public async Task Es_idempotente_si_ya_esta_en_los_valores_previos_no_vuelve_a_escribir()
    {
        var m = new Mundo();
        var comando = new RestaurarAnotacionAcreditacionCommand(
            m.Acreditacion.Id, EstadoAcreditacion.PendienteDeSubir, VigenciaEnPlataforma.SinConfirmar, Guid.NewGuid());

        var r = await m.Restaurar().Handle(comando, CancellationToken.None);

        r.EsExitoso.Should().BeTrue();
        m.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Fuera_de_alcance_responde_igual_que_una_acreditacion_inexistente()
    {
        var m = new Mundo(dentroDeAlcance: false);

        var r = await m.Restaurar().Handle(
            new RestaurarAnotacionAcreditacionCommand(m.Acreditacion.Id, EstadoAcreditacion.Subida, VigenciaEnPlataforma.SinConfirmar, Guid.NewGuid()),
            CancellationToken.None);

        r.EsFallido.Should().BeTrue();
        r.Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
        m.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(EstadoAcreditacion.Subida)]
    [InlineData(EstadoAcreditacion.PendienteDeSubir)]
    public async Task Solo_la_vigencia_se_corrige_si_la_acreditacion_no_esta_aceptada_y_no_vale_para_cambiar_el_estado(EstadoAcreditacion actual)
    {
        var m = new Mundo();
        if (actual == EstadoAcreditacion.Subida) m.Acreditacion.MarcarSubida();
        var version = m.Acreditacion.Version;

        // Un «previo» fabricado: de Subida/Pendiente a NoRequerida no es deshacer ninguna anotación.
        var r = await m.Restaurar().Handle(
            new RestaurarAnotacionAcreditacionCommand(m.Acreditacion.Id, EstadoAcreditacion.NoRequerida, VigenciaEnPlataforma.SinConfirmar, version),
            CancellationToken.None);

        r.EsFallido.Should().BeTrue();
        r.Error.Codigo.Should().Be("Acreditacion.DeshacerNoValido");
        m.Acreditacion.Estado.Should().Be(actual);
        m.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task No_se_devuelve_a_Rechazada_sin_rechazo_ni_con_una_vigencia_anotada()
    {
        var m = new Mundo();
        m.Acreditacion.MarcarAceptada(Nueva);

        var sinHistorial = await m.Restaurar().Handle(
            new RestaurarAnotacionAcreditacionCommand(m.Acreditacion.Id, EstadoAcreditacion.Rechazada, VigenciaEnPlataforma.SinConfirmar, m.Acreditacion.Version),
            CancellationToken.None);

        sinHistorial.Error.Codigo.Should().Be("Acreditacion.DeshacerNoValido", "Rechazada sin ningún rechazo en el historial es incoherente");
        m.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Aceptada);
    }

    [Fact]
    public async Task Se_puede_devolver_a_Rechazada_con_su_historial_y_vigencia_sin_confirmar_pero_no_con_una_anotada()
    {
        var m = new Mundo();
        m.Acreditacion.Rechazar(CausaRechazoAcreditacion.Ilegible, "Firma ilegible", DateTime.UtcNow);
        var recibo = (await m.Aceptar().Handle(new MarcarAcreditacionAceptadaCommand(m.Acreditacion.Id, Nueva, m.Acreditacion.Version), CancellationToken.None)).Valor;
        recibo.EstadoPrevio.Should().Be(EstadoAcreditacion.Rechazada);

        var conVigencia = await m.Restaurar().Handle(
            new RestaurarAnotacionAcreditacionCommand(recibo.AcreditacionId, EstadoAcreditacion.Rechazada, Nueva, recibo.VersionResultante),
            CancellationToken.None);
        conVigencia.EsFallido.Should().BeTrue("Rechazar fija SinConfirmar: una rechazada con fecha anotada no existe");

        var ok = await m.Restaurar().Handle(
            new RestaurarAnotacionAcreditacionCommand(recibo.AcreditacionId, recibo.EstadoPrevio, recibo.VigenciaPrevia, recibo.VersionResultante),
            CancellationToken.None);
        ok.EsExitoso.Should().BeTrue();
        m.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Rechazada);
        m.Acreditacion.HistorialRechazos.Should().HaveCount(1, "el historial de rechazos nunca se toca");
    }

    [Fact]
    public void La_version_es_obligatoria_en_el_comando()
    {
        var v = new RestaurarAnotacionAcreditacionCommandValidator().Validate(
            new RestaurarAnotacionAcreditacionCommand(Guid.NewGuid(), EstadoAcreditacion.Subida, VigenciaEnPlataforma.SinConfirmar, Guid.Empty));

        v.IsValid.Should().BeFalse("Guid.Empty significa «sin comprobación» en ConcurrenciaOptimista y aquí no puede valer");
    }
}
