using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// Guardar un Documento sin archivo nuevo: cambiar solo la nota interna no devuelve nada a Pendiente de subir, y cambiar la
/// emisión o la vigencia sí (Chris, 2026-12-25). El handler, el Documento y las acreditaciones son los reales.
/// </summary>
public class AcreditacionesAlCorregirElDocumentoTests
{
    private static readonly DateOnly VigenteEnPlataforma = DiaDeNegocio.Hoy().AddMonths(6);

    /// <summary>
    /// Una acreditación en cada estado. Si el Tipo es de vencimiento automático, el del Documento (5 años) no es el que hoy se
    /// calcularía (12 meses).
    /// </summary>
    private sealed class Escenario
    {
        public MundoAcreditaciones Mundo { get; } = new();
        public DocumentoRepositorioFalso Documentos { get; } = new();
        public Documento Documento { get; }
        public Dictionary<EstadoAcreditacion, AcreditacionDocumentoPlataforma> Por { get; } = [];
        public Dictionary<EstadoAcreditacion, Guid> VersionPrevia { get; }

        public Escenario(bool automatico)
        {
            var tipo = new TipoDocumento(
                "Certificado", automatico ? 12 : null, automatico, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
            Mundo.TiposDocumentoContexto.ListaTiposDocumento.Add(tipo);
            Documento = Mundo.DocumentoDe(Mundo.Trabajador(), tipo);
            Documento.AdjuntarArchivo("original.pdf");
            Documentos.Documentos.Add(Documento);

            foreach (var estado in Enum.GetValues<EstadoAcreditacion>())
            {
                var acreditacion = new AcreditacionDocumentoPlataforma(Documento.Id, Guid.NewGuid());
                switch (estado)
                {
                    case EstadoAcreditacion.Subida: acreditacion.MarcarSubida(); break;
                    case EstadoAcreditacion.Aceptada: acreditacion.MarcarAceptada(VigenciaEnPlataforma.VenceEl(VigenteEnPlataforma)); break;
                    case EstadoAcreditacion.Rechazada: acreditacion.Rechazar(CausaRechazoAcreditacion.Ilegible, "Borroso.", DateTime.UtcNow); break;
                    case EstadoAcreditacion.NoRequerida: acreditacion.MarcarNoRequerida(); break;
                }
                acreditacion.Estado.Should().Be(estado, "precondición");
                Mundo.Acreditaciones.Agregar(acreditacion);
                Por[estado] = acreditacion;
            }
            Mundo.Acreditaciones.MarcarGuardadas();
            VersionPrevia = Por.ToDictionary(p => p.Key, p => p.Value.Version);
        }

        public async Task GuardarAsync(RenovarDocumentoCommand comando)
        {
            var resultado = await new RenovarDocumentoCommandHandler(
                Documentos, Mundo.TiposDocumentoContexto, new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(),
                new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(), Mundo.Acreditaciones,
                Mundo.Servicio(), new SerializacionAltasAcreditacionEmpresaFalsa(), new PublisherFalso(), new UnitOfWorkFalso(),
                new VerificadorArchivoAlmacenadoPermisivo(), Mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso(), new RelevoDeteccionTrabajadoresFalso())
                .Handle(comando, CancellationToken.None);
            resultado.EsExitoso.Should().BeTrue();
            resultado.Valor.Should().Be(Documento.Id, "precondición: es una corrección del mismo registro");
        }

        public void DebenSeguirIgual()
        {
            foreach (var (estado, acreditacion) in Por)
            {
                acreditacion.Estado.Should().Be(estado);
                acreditacion.Version.Should().Be(VersionPrevia[estado], "no se ha tocado: quien la tenga abierta puede seguir");
            }
            Por[EstadoAcreditacion.Aceptada].Vigencia.FechaVencimiento.Should().Be(VigenteEnPlataforma);
        }

        public void DebenVolverAPendiente() =>
            Por.Values.Should().OnlyContain(a => a.Estado == EstadoAcreditacion.PendienteDeSubir && a.Vigencia.EstaSinConfirmar);
    }

    /// <summary>Lo que envían la ficha (reenvía el vencimiento, sin archivo) y el formulario (reenvía el archivo).</summary>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task Cambiar_solo_la_nota_no_devuelve_ninguna_acreditacion_a_pendiente(
        bool automatico, bool reenviaVencimiento, bool reenviaArchivo)
    {
        var escenario = new Escenario(automatico);
        var documento = escenario.Documento;

        await escenario.GuardarAsync(new RenovarDocumentoCommand(
            documento.Id, documento.FechaEmision, reenviaVencimiento ? documento.FechaVencimiento : null,
            reenviaArchivo ? documento.ArchivoUrl : null, "Nota interna", documento.Version));

        documento.Comentarios.Should().Be("Nota interna");
        escenario.DebenSeguirIgual();
    }

    [Fact]
    public async Task Cambiar_solo_la_nota_de_un_documento_que_no_caduca_no_devuelve_nada_a_pendiente()
    {
        var escenario = new Escenario(automatico: false);
        var documento = escenario.Documento;
        documento.CorregirVigencia(documento.FechaEmision, VigenciaDocumento.NoCaduca);

        await escenario.GuardarAsync(new RenovarDocumentoCommand(
            documento.Id, documento.FechaEmision, null, null, "Nota interna", documento.Version, NoCaduca: true));

        escenario.DebenSeguirIgual();
    }

    /// <summary>
    /// La ficha se abrió con otro plazo: enseñó el vencimiento vacío (la fecha era la calculada) o el que hubiera, y al
    /// guardar el tipo ya es otro. Lo que nadie tocó no es una decisión.
    /// </summary>
    [Theory]
    [InlineData(true, 6, false)] // el plazo se amplió a 12 meses
    [InlineData(true, 24, false)] // se acortó a 12
    [InlineData(true, null, true)] // ahora vence automáticamente; la ficha enseñaba «no caduca»
    [InlineData(false, 6, false)] // dejó de vencer automáticamente
    [InlineData(false, 6, false, false)] // lo mismo, sin cambiar siquiera la nota
    public async Task Cambiar_solo_la_nota_con_la_ficha_abierta_antes_de_cambiar_el_tipo_conserva_la_vigencia(
        bool automatico, int? mesesGuardados, bool noCaducaEnsenado, bool cambiaLaNota = true)
    {
        var escenario = new Escenario(automatico);
        var documento = escenario.Documento;
        var guardada = mesesGuardados is { } meses
            ? VigenciaDocumento.VenceEl(documento.FechaEmision.AddMonths(meses))
            : VigenciaDocumento.NoCaduca;
        documento.CorregirVigencia(documento.FechaEmision, guardada);

        await escenario.GuardarAsync(new RenovarDocumentoCommand(
            documento.Id, documento.FechaEmision, null, null, cambiaLaNota ? "Nota interna" : documento.Comentarios, documento.Version,
            NoCaduca: noCaducaEnsenado, VencimientoRevisado: true, VencimientoSinTocar: true));

        documento.Comentarios.Should().Be(cambiaLaNota ? "Nota interna" : null);
        documento.Vigencia.Should().Be(guardada);
        escenario.DebenSeguirIgual();
    }

    /// <summary>La fecha que nadie vio salía de la emisión que se corrige: queda por confirmar, no se da por buena.</summary>
    [Fact]
    public async Task Corregir_la_emision_de_un_tipo_que_dejo_de_vencer_automaticamente_deja_la_vigencia_sin_confirmar()
    {
        var escenario = new Escenario(automatico: false);
        var documento = escenario.Documento;
        documento.FechaVencimiento.Should().NotBeNull("precondición");

        await escenario.GuardarAsync(new RenovarDocumentoCommand(
            documento.Id, documento.FechaEmision.AddDays(-1), null, null, null, documento.Version,
            VencimientoRevisado: true, VencimientoSinTocar: true));

        documento.Vigencia.Should().Be(VigenciaDocumento.SinConfirmar);
        escenario.DebenVolverAPendiente();
    }

    [Theory]
    [InlineData("emision")]
    [InlineData("vencimiento")]
    [InlineData("no caduca")]
    [InlineData("sin vencimiento")]
    public async Task Cambiar_un_dato_aunque_se_cambie_tambien_la_nota_las_devuelve_todas_a_pendiente(string dato)
    {
        var escenario = new Escenario(automatico: false);
        var documento = escenario.Documento;
        var igual = new RenovarDocumentoCommand(
            documento.Id, documento.FechaEmision, documento.FechaVencimiento, null, "Nota interna", documento.Version);

        await escenario.GuardarAsync(dato switch
        {
            "emision" => igual with { FechaEmision = documento.FechaEmision.AddDays(-1) },
            "vencimiento" => igual with { FechaVencimientoManual = documento.FechaVencimiento!.Value.AddDays(-1) },
            "no caduca" => igual with { FechaVencimientoManual = null, NoCaduca = true },
            _ => igual with { FechaVencimientoManual = null, VencimientoRevisado = true },
        });

        escenario.DebenVolverAPendiente();
    }

    [Fact]
    public async Task Guardar_sin_tocar_nada_un_documento_cuya_vigencia_se_vuelve_a_calcular_las_devuelve_a_pendiente()
    {
        var escenario = new Escenario(automatico: true);
        var documento = escenario.Documento;
        documento.CorregirVigencia(documento.FechaEmision, VigenciaDocumento.SinConfirmar);

        await escenario.GuardarAsync(new RenovarDocumentoCommand(
            documento.Id, documento.FechaEmision, null, null, documento.Comentarios, documento.Version));

        documento.FechaVencimiento.Should().Be(documento.FechaEmision.AddMonths(12), "precondición: la vigencia cambia");
        escenario.DebenVolverAPendiente();
    }
}
