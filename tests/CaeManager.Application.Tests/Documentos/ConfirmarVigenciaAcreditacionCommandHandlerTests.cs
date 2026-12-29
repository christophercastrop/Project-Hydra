using CaeManager.Application.Documentos;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.ConfirmarVigenciaAcreditacion;
using CaeManager.Application.Documentos.Commands;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// «Anotar vigencia» solo escribe sobre una acreditación Aceptada. La pantalla (fila o bloque) solo ofrece la acción
/// para las Aceptadas, pero entre que se abre el modal y se guarda alguien puede rechazarla o devolverla a pendiente:
/// la precondición vive en el servidor, no en lo que la pantalla vio.
/// </summary>
public class ConfirmarVigenciaAcreditacionCommandHandlerTests
{
    private static readonly VigenciaEnPlataforma Nueva = VigenciaEnPlataforma.VenceEl(new DateOnly(2027, 3, 14));

    private sealed class Mundo
    {
        public Documento Documento { get; } = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        public AcreditacionDocumentoPlataforma Acreditacion { get; }
        public UnitOfWorkFalso UnitOfWork { get; } = new();
        private readonly DocumentoRepositorioFalso _documentos = new();
        private readonly AcreditacionDocumentoPlataformaRepositorioFalso _acreditaciones = new();

        public Mundo()
        {
            Acreditacion = new AcreditacionDocumentoPlataforma(Documento.Id, Guid.NewGuid());
            _documentos.Agregar(Documento);
            _acreditaciones.Agregar(Acreditacion);
        }

        public Task<Result<ResultadoAnotacionAcreditacionDto>> AnotarAsync(bool soloSinConfirmar = false, Guid? vista = null) =>
            new ConfirmarVigenciaAcreditacionCommandHandler(_acreditaciones, _documentos, new AlcanceDatosServiceFalso(),
                    new ProyectosQueryContextFalso(), new CentrosQueryContextFalso(), UnitOfWork)
                .Handle(new ConfirmarVigenciaAcreditacionCommand(Acreditacion.Id, Nueva, vista ?? Acreditacion.Version, soloSinConfirmar), CancellationToken.None);
    }

    [Theory]
    [InlineData("pendiente")]
    [InlineData("subida")]
    [InlineData("rechazada")]
    public async Task Sobre_una_acreditacion_que_no_esta_aceptada_falla_y_no_escribe(string estado)
    {
        var m = new Mundo();
        if (estado is "subida" or "rechazada") m.Acreditacion.MarcarSubida();
        if (estado == "rechazada") m.Acreditacion.Rechazar(CausaRechazoAcreditacion.Ilegible, "Firma ilegible", DateTime.UtcNow);
        var estadoAntes = m.Acreditacion.Estado;
        var versionAntes = m.Acreditacion.Version;

        var r = await m.AnotarAsync();

        r.EsFallido.Should().BeTrue(estado);
        r.Error.Codigo.Should().Be("Acreditacion.NoAceptada");
        m.Acreditacion.Estado.Should().Be(estadoAntes);
        m.Acreditacion.Vigencia.EstaSinConfirmar.Should().BeTrue("no se anota nada");
        m.Acreditacion.Version.Should().Be(versionAntes);
        m.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_una_version_anterior_a_la_que_hay_no_se_anota()
    {
        var m = new Mundo();
        m.Acreditacion.MarcarAceptada(VigenciaEnPlataforma.SinConfirmar);

        var r = await m.AnotarAsync(vista: Guid.NewGuid());

        r.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        m.Acreditacion.Vigencia.EstaSinConfirmar.Should().BeTrue();
        m.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sobre_un_documento_ya_sustituido_no_se_anota()
    {
        var m = new Mundo();
        m.Acreditacion.MarcarAceptada(VigenciaEnPlataforma.SinConfirmar);
        m.Documento.SustituirPor(Documento.DeTrabajador(m.Documento.TrabajadorId!.Value, m.Documento.TipoDocumentoId, new DateOnly(2026, 2, 1), VigenciaDocumento.NoCaduca), MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        var r = await m.AnotarAsync();

        r.Error.Codigo.Should().Be(DocumentoEnHistorial.NuevoError().Codigo);
        m.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_no_requerida_sigue_respondiendo_que_la_plataforma_no_lo_pide()
    {
        var m = new Mundo();
        m.Acreditacion.MarcarNoRequerida();

        var r = await m.AnotarAsync();

        r.Error.Codigo.Should().Be("Acreditacion.NoRequerida", "el motivo más preciso va antes que «ya no está validada»");
        m.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// El bloque eligió acreditaciones sin vigencia: conserva la que otra persona confirmó con el diálogo abierto. La
    /// anotación individual sí corrige la que hubiera.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task El_bloque_solo_anota_las_que_siguen_sin_confirmar(bool soloSinConfirmar, bool yaConfirmada)
    {
        var m = new Mundo();
        var previa = yaConfirmada ? VigenciaEnPlataforma.VenceEl(new DateOnly(2026, 12, 31)) : VigenciaEnPlataforma.SinConfirmar;
        m.Acreditacion.MarcarAceptada(previa);
        var seConserva = soloSinConfirmar && yaConfirmada;

        var r = await m.AnotarAsync(soloSinConfirmar);

        r.EsFallido.Should().Be(seConserva);
        if (seConserva) r.Error.Codigo.Should().Be("Acreditacion.VigenciaYaConfirmada");
        m.Acreditacion.Vigencia.Should().Be(seConserva ? previa : Nueva);
        m.UnitOfWork.VecesGuardado.Should().Be(seConserva ? 0 : 1);
    }

    /// <summary>
    /// Sigue aceptada y sin vigencia, pero ya no es la que se vio: entre medias cambió de Plataforma CAE y se volvió a aceptar. La fecha
    /// se escribió mirando la anterior.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_que_cambio_desde_que_se_abrio_el_dialogo_no_se_anota(bool soloSinConfirmar)
    {
        var m = new Mundo();
        m.Acreditacion.MarcarAceptada(VigenciaEnPlataforma.SinConfirmar);
        var vista = m.Acreditacion.Version;
        m.Acreditacion.ReiniciarPorCambioDePlataforma();
        m.Acreditacion.MarcarAceptada(VigenciaEnPlataforma.SinConfirmar);

        var r = await m.AnotarAsync(soloSinConfirmar, vista);

        r.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        m.Acreditacion.Vigencia.EstaSinConfirmar.Should().BeTrue();
        m.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sobre_una_acreditacion_aceptada_anota_la_vigencia_y_guarda()
    {
        var m = new Mundo();
        m.Acreditacion.MarcarAceptada(VigenciaEnPlataforma.SinConfirmar);

        var r = await m.AnotarAsync();

        r.EsExitoso.Should().BeTrue();
        m.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Aceptada);
        m.Acreditacion.Vigencia.Should().Be(Nueva);
        m.UnitOfWork.VecesGuardado.Should().Be(1);
    }
}
