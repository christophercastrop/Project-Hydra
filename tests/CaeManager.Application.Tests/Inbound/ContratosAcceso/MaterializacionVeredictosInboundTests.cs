using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>B-22: cada veredicto vencido se materializa por separado, con los dobles de <see cref="EvidenciasInboundTests"/>.</summary>
public partial class EvidenciasInboundTests
{
    public static TheoryData<Exception> FallosDelArchivo => new()
    {
        new InvalidDataException("El archivo no supera la verificación de integridad."),
        new CryptographicException("clave no disponible"),
        new IOException("lectura interrumpida"),
        new UnauthorizedAccessException("sin permiso sobre el archivo"),
        new DirectoryNotFoundException("sin la carpeta del Tenant")
    };

    [Theory]
    [MemberData(nameof(FallosDelArchivo))]
    public async Task Un_archivo_que_no_se_puede_abrir_deja_su_veredicto_en_ventana_y_se_aplican_los_demas(Exception fallo)
    {
        var primero = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-40));
        var segundo = VeredictoEnVentana(Ahora.AddSeconds(-30));
        var tercero = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-20));
        var originales = new OriginalesConPrimeraApertura(_originales, () => throw fallo);

        var materializar = () => Materializar(Ahora, registrar: RegistrarCon(originales))
            .Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        (await materializar.Should().ThrowAsync<Exception>("quien llama sigue viendo el fallo")).Which.Should().BeSameAs(fallo);
        ComprobarQueSoloFalla(primero, segundo, tercero);
        _almacen.Guardados.Should().HaveCount(2);

        // El archivo vuelve a leerse: la siguiente lectura aplica el que quedaba.
        var despues = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        despues.Valor.Should().Be(1);
        primero.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
    }

    [Fact]
    public async Task Un_archivo_que_falta_descarta_su_veredicto_y_se_aplican_los_demas()
    {
        var primero = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-40));
        var segundo = VeredictoEnVentana(Ahora.AddSeconds(-30));
        var originales = new OriginalesConPrimeraApertura(_originales, () => throw new FileNotFoundException());

        var resultado = await Materializar(Ahora, registrar: RegistrarCon(originales))
            .Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(1);
        primero.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        segundo.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
    }

    public static TheoryData<Exception> AperturasQueNoLlegan => new()
    {
        new FileNotFoundException(),
        new DirectoryNotFoundException(),
        new UnauthorizedAccessException()
    };

    /// <summary>Quien decide en la pantalla recibe la misma respuesta en los tres casos, y no se guarda nada.</summary>
    [Theory]
    [MemberData(nameof(AperturasQueNoLlegan))]
    public async Task Sin_poder_abrir_el_original_las_decisiones_en_pantalla_responden_sin_archivo(Exception fallo)
    {
        var lote = await ProponerAsync(OtroCentro().Id);
        _originales.Fallo = fallo;

        (await Registrar().Handle(Comando(), CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.OriginalSinArchivo);
        (await RegistrarVeredicto().Handle(ComandoVeredicto(), CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.OriginalSinArchivo);
        (await new ObtenerArchivoParaValidarInboundQueryHandler(_contratos, Alcance(_cliente), Gestor(), _lector, _originales,
            new AutorizacionInboundQuePermite()).Handle(new(_contrato.Id, _documento), CancellationToken.None)).Should().BeNull();

        // El lote abre el original dos veces: la segunda, con las filas bloqueadas.
        _originales.Fallo = null;
        _serializacionFechas.AntesDeBloquear = () => _originales.Fallo = fallo;
        (await RegistroLote().Handle(lote, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.OriginalSinArchivo);

        _veredictos.Lista.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_copia_que_no_se_puede_guardar_deja_su_veredicto_en_ventana_y_se_aplican_los_demas()
    {
        var primero = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-40));
        var segundo = VeredictoEnVentana(Ahora.AddSeconds(-30));
        var tercero = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-20));
        var fallo = new IOException("escritura interrumpida");
        _almacen.DespuesDeCopiar = () =>
        {
            _almacen.DespuesDeCopiar = null;
            throw fallo;
        };

        var materializar = () => Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        (await materializar.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(fallo);
        ComprobarQueSoloFalla(primero, segundo, tercero);
    }

    [Fact]
    public async Task Con_varios_fallos_del_almacen_se_prueban_todos_y_se_lanza_el_primero()
    {
        var primero = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-40));
        var segundo = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-30));
        var tercero = VeredictoEnVentana(Ahora.AddSeconds(-20));
        var fallo = new InvalidDataException("el primero");
        var registro = new RegistroConFallos(new()
        {
            [primero.Id] = fallo,
            [segundo.Id] = new IOException("el segundo")
        }, Registrar(usuario: Gestor(), reloj: new RelojFijo(Ahora)));

        var materializar = () => Materializar(Ahora, registrar: registro).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        (await materializar.Should().ThrowAsync<InvalidDataException>()).Which.Should().BeSameAs(fallo);
        tercero.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        _descarte.Veces.Should().Be(2);
    }

    [Theory]
    [InlineData("contenido sin cabecera")]
    [InlineData("")]
    public async Task Un_contenido_que_no_es_del_formato_del_archivo_deja_su_veredicto_en_ventana_y_se_aplican_los_demas(string leido)
    {
        var primero = VeredictoEnVentana(Ahora.AddSeconds(-40));
        var segundo = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-30));
        var originales = new OriginalesConPrimeraApertura(_originales, () => new MemoryStream(Encoding.UTF8.GetBytes(leido)));

        var materializar = () => Materializar(Ahora, registrar: RegistrarCon(originales))
            .Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        await materializar.Should().ThrowAsync<InvalidDataException>();
        primero.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        segundo.Estado.Should().Be(EstadoVeredictoInbound.Materializado);

        (await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None)).Valor.Should().Be(1);
        primero.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
    }

    [Fact]
    public async Task Un_original_sustituido_por_otro_del_mismo_formato_descarta_su_veredicto()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));
        _originales.Archivos[(_tenantContratista, _referenciaOriginal)] = "%PDF-1.7 otra entrega"u8.ToArray();

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        _almacen.Guardados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_original_que_no_se_lista_un_dia_despues_con_la_autorizacion_vigente_cierra_su_veredicto(bool renovado)
    {
        var veredicto = VeredictoVencidoHace(RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal);
        SinSuDocumento(veredicto);
        // Como en la base: el Documento sustituido deja de listarse y el nuevo es otro Documento.
        if (renovado)
            _lector.Documentos.Add(Documento(Guid.NewGuid(), soloConclusion: false));

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        _repositorio.Agregadas.Should().BeEmpty("la decisión no pasa nunca al Documento nuevo");
        _originales.Aperturas.Should().BeEmpty();
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
    }

    [Fact]
    public async Task Un_original_que_no_se_lista_desde_hace_menos_de_un_dia_deja_su_veredicto_en_ventana()
    {
        var veredicto = VeredictoVencidoHace(RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal - TimeSpan.FromSeconds(1));
        SinSuDocumento(veredicto);

        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "puede ser una ausencia breve");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_autorizacion_vigente_antes_o_despues_del_listado_el_veredicto_sigue_en_ventana_por_antiguo_que_sea(bool antes)
    {
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(365));
        SinSuDocumento(veredicto);
        void Terminar() => _lector.Autorizacion = _lector.Autorizacion! with { VigenteHoy = false };
        if (antes)
            Terminar();
        else
            _lector.DespuesDeListar = Terminar;

        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "la autorización puede volver");
    }

    private VeredictoInbound VeredictoVencidoHace(TimeSpan intervalo, RechazoInicialEvidenciaInbound? rechazo = null) =>
        VeredictoEnVentana(Ahora - VeredictoInbound.VentanaDeshacer - intervalo, rechazo: rechazo);

    private void SinSuDocumento(VeredictoInbound veredicto) =>
        _lector.Documentos.RemoveAll(d => d.DocumentoId == veredicto.DocumentoOrigenId);

    private void ComprobarQueSoloFalla(VeredictoInbound conFallo, VeredictoInbound segundo, VeredictoInbound tercero)
    {
        conFallo.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "el fallo puede ser pasajero y descartar no tiene vuelta atrás");
        conFallo.EvidenciaId.Should().BeNull();
        segundo.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        tercero.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        _repositorio.Agregadas.Select(e => e.DocumentoOrigenId).Should().Equal(segundo.DocumentoOrigenId, tercero.DocumentoOrigenId);
        _descarte.Veces.Should().Be(1, "lo que dejara a medias no puede viajar en el guardado del siguiente");
    }

    public static TheoryData<Exception> FallosQueNoSonDelArchivo => new()
    {
        new OperationCanceledException(),
        new PresupuestoMemoriaAgotadoException(),
        new InvalidOperationException("ajeno al archivo"),
        new DbUpdateException("la base rechazó el guardado", new IOException("red")),
        new ErrorDeLaBase("57P01", restriccion: null)
    };

    [Theory]
    [MemberData(nameof(FallosQueNoSonDelArchivo))]
    public async Task Los_fallos_que_no_son_del_almacen_cortan_en_el_acto(Exception fallo)
    {
        var primero = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-40));
        var segundo = VeredictoEnVentana(Ahora.AddSeconds(-30));
        var registro = new RegistroConFallos(new() { [primero.Id] = fallo }, Registrar(usuario: Gestor(), reloj: new RelojFijo(Ahora)));

        var materializar = () => Materializar(Ahora, registrar: registro).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        (await materializar.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fallo);
        segundo.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        _descarte.Veces.Should().Be(0);
    }

    private VeredictoInbound VeredictoVencidoDeOtroDocumento(DateTimeOffset registradoEn)
    {
        var documento = Guid.NewGuid();
        _lector.Documentos.Add(Documento(documento, soloConclusion: false));
        var objeto = new VeredictoInbound.Objeto(_contrato.Id, _tenantContratista, documento, HuellaDelContenido,
            _tipoFormacion.Id, FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento);
        var veredicto = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _gestor, registradoEn.UtcDateTime);
        _veredictos.Lista.Add(veredicto);
        return veredicto;
    }

    // El Registrar de EvidenciasInboundTests, con otro almacén de originales.
    private RegistrarEvidenciaInboundCommandHandler RegistrarCon(IAlmacenOriginalesInbound originales) =>
        new(_contratos, new Requisitos.PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, _empresas, Alcance(_cliente), Gestor(), _lector, originales,
            _almacen, _repositorio, _unidad, new RelojFijo(Ahora), new EvidenciasQueryContextFalso(_repositorio.Agregadas), _registro,
            new AutorizacionInboundQuePermite(), new ActorFijo(SinImpersonacion), _serializacionFechas,
            new VeredictosQueryContextFalso(_veredictos.Lista), _veredictos);

    // Solo cambia la primera apertura, que es la del veredicto más antiguo.
    private sealed class OriginalesConPrimeraApertura(IAlmacenOriginalesInbound interno, Func<Stream> primera) : IAlmacenOriginalesInbound
    {
        private bool _abierto;

        public Task<Stream> AbrirOriginalAsync(ArchivoInboundDto archivo, CancellationToken cancellationToken = default)
        {
            if (_abierto)
                return interno.AbrirOriginalAsync(archivo, cancellationToken);
            _abierto = true;
            return Task.FromResult(primera());
        }
    }

    // El registro real, salvo para los veredictos indicados.
    private sealed class RegistroConFallos(Dictionary<Guid, Exception> fallos, IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>> interno)
        : IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>>
    {
        public Task<Result<Guid>> Handle(RegistrarEvidenciaInboundCommand request, CancellationToken cancellationToken) =>
            fallos.TryGetValue(request.VeredictoId!.Value, out var fallo)
                ? Task.FromException<Result<Guid>>(fallo)
                : interno.Handle(request, cancellationToken);
    }
}
