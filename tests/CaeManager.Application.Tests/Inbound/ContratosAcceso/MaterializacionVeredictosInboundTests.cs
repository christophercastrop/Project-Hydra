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
        new DirectoryNotFoundException("sin la carpeta del Tenant"),
        new FileNotFoundException("el almacén no lo encuentra")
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
            new AutorizacionInboundQuePermite(), new EvidenciasQueryContextFalso(_repositorio.Agregadas),
            new VeredictosQueryContextFalso(_veredictos.Lista)).Handle(new(_contrato.Id, _documento), CancellationToken.None)).Should().BeNull();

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
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(2));
        FaltaDesdeHace(veredicto, RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal);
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
    public async Task Una_retirada_segun_el_plazo_de_03_no_descarta_la_primera_ausencia_de_04()
    {
        var veredicto = VeredictoVencidoHace(TimeSpan.FromHours(25));
        SinSuDocumento(veredicto);
        var comando = new MaterializarVeredictosInboundCommand();
        await Materializar(Ahora).Handle(comando, CancellationToken.None);
        veredicto.AusenciaConfirmadaDesdeUtc.Should().Be(Ahora.UtcDateTime);

        // 03 devolvía OriginalRetirado al superar las 24 horas desde el fin de Deshacer.
        await Materializar(Ahora.AddMinutes(1), registrar: new RegistroConOriginalRetirado())
            .Handle(comando, CancellationToken.None);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        veredicto.AusenciaConfirmadaDesdeUtc.Should().Be(Ahora.UtcDateTime);

        await Materializar(Ahora.AddHours(24)).Handle(comando, CancellationToken.None);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
    }

    [Fact]
    public async Task Las_24_horas_cuentan_desde_la_primera_ausencia_y_no_desde_la_decision()
    {
        RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal.Should().Be(TimeSpan.FromHours(24));
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(365));
        SinSuDocumento(veredicto);
        async Task LeerEn(DateTimeOffset ahora) =>
            await Materializar(ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        await LeerEn(Ahora);

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "puede ser una ausencia breve, por antigua que sea la decisión");
        veredicto.OriginalFaltaDesdeUtc.Should().Be(Ahora.UtcDateTime);

        await LeerEn(Ahora + RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal - TimeSpan.FromSeconds(1));

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        veredicto.OriginalFaltaDesdeUtc.Should().Be(Ahora.UtcDateTime, "cuenta la primera vez");

        await LeerEn(Ahora + RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal);

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
    }

    [Fact]
    public async Task Si_el_original_reaparece_se_olvida_desde_cuando_faltaba()
    {
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(2));
        FaltaDesdeHace(veredicto, TimeSpan.FromHours(23));
        // Sigue en ventana tras la lectura: el archivo se lista, pero no se puede abrir.
        _originales.Fallo = new IOException("lectura interrumpida");

        var materializar = () => Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        await materializar.Should().ThrowAsync<IOException>();
        veredicto.OriginalFaltaDesdeUtc.Should().BeNull();
        _orden.Should().Contain("SaveChanges", "olvidar la marca se guarda aunque luego no se aplique");
    }

    /// <summary>
    /// La marca es token de concurrencia: si otro contexto la cambia, el guardado de quien la anota o descarta con ella no
    /// toca la fila. La cola sigue y el cambio rechazado no queda pendiente.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_la_marca_de_ausencia_cambia_mientras_tanto_no_falla_y_no_deja_el_cambio_pendiente(bool alDescartar)
    {
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(2));
        if (alDescartar)
            FaltaDesdeHace(veredicto, RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal);
        SinSuDocumento(veredicto);
        _unidad.ExcepcionAlGuardar = new ConflictoDeConcurrencia(veredicto);

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        _descarte.Veces.Should().Be(1);
        _veredictos.Relecturas.Should().Be(1, "descartar no relee: con la marca recién leída no chocaría con quien la cambió");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_conflicto_de_otra_fila_no_se_calla(bool alDescartar)
    {
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(2));
        if (alDescartar)
            FaltaDesdeHace(veredicto, RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal);
        SinSuDocumento(veredicto);
        var otro = VeredictoVencidoHace(TimeSpan.FromDays(2));
        _veredictos.Lista.Remove(otro);
        otro.Id.Should().NotBe(veredicto.Id);
        _unidad.ExcepcionAlGuardar = new ConflictoDeConcurrencia(otro);

        var materializar = () => Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        (await materializar.Should().ThrowAsync<DbUpdateConcurrencyException>()).Which.Should().BeSameAs(_unidad.ExcepcionAlGuardar);
    }

    /// <summary>Quien ve el original sin marca no escribe nada: lo que protege la anotación es listar otra vez ya escrita.</summary>
    [Fact]
    public async Task Un_original_que_reaparece_entre_el_listado_y_la_anotacion_no_deja_la_marca()
    {
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(2));
        var documento = _lector.Documentos.Single(d => d.DocumentoId == veredicto.DocumentoOrigenId);
        SinSuDocumento(veredicto);
        _lector.DespuesDeListar = () =>
        {
            _lector.DespuesDeListar = null;
            _lector.Documentos.Add(documento);
        };

        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        veredicto.OriginalFaltaDesdeUtc.Should().BeNull();
        _orden.Count(paso => paso == "SaveChanges").Should().Be(2, "se anota y se olvida");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Las_24_horas_no_empiezan_hasta_que_la_confirmacion_termina(bool seInterrumpe)
    {
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(2));
        SinSuDocumento(veredicto);
        var autorizacion = _lector.Autorizacion!;
        var listados = 0;
        _lector.DespuesDeListar = () =>
        {
            if (++listados < 2)
                return;
            if (seInterrumpe)
                throw new OperationCanceledException();
            _lector.Autorizacion = autorizacion with { VigenteHoy = false };
        };
        Task<Result<int>> LeerEn(DateTimeOffset ahora) =>
            Materializar(ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        var primera = () => LeerEn(Ahora);
        if (seInterrumpe)
            await primera.Should().ThrowAsync<OperationCanceledException>();
        else
            await primera();

        listados.Should().Be(2);
        veredicto.AusenciaConfirmadaDesdeUtc.Should().BeNull();
        _lector.DespuesDeListar = null;
        _lector.Autorizacion = autorizacion;
        var despues = Ahora + RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal;

        await LeerEn(despues);

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        veredicto.AusenciaConfirmadaDesdeUtc.Should().Be(despues.UtcDateTime);

        await LeerEn(despues + RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal);

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
    }

    [Fact]
    public async Task Un_listado_que_no_se_puede_leer_no_toca_desde_cuando_falta()
    {
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(2));
        FaltaDesdeHace(veredicto, TimeSpan.FromDays(1));
        var desde = veredicto.OriginalFaltaDesdeUtc;
        SinSuDocumento(veredicto);
        _lector.DespuesDeListar = () => throw new InvalidOperationException("listado interrumpido");

        var materializar = () => Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        await materializar.Should().ThrowAsync<InvalidOperationException>();
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        veredicto.OriginalFaltaDesdeUtc.Should().Be(desde);
    }

    /// <summary>Con el plazo cumplido, una lectura suelta sin el Documento no basta para cerrar.</summary>
    [Theory]
    [InlineData("el original vuelve")]
    [InlineData("la autorización acaba")]
    [InlineData("sigue sin listarse")]
    public async Task Antes_de_cerrar_por_falta_del_original_se_vuelve_a_listar(string caso)
    {
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(3));
        FaltaDesdeHace(veredicto, TimeSpan.FromDays(2));
        var desde = veredicto.OriginalFaltaDesdeUtc;
        var documento = _lector.Documentos.Single(d => d.DocumentoId == veredicto.DocumentoOrigenId);
        SinSuDocumento(veredicto);
        var listados = 0;
        _lector.DespuesDeListar = () =>
        {
            listados++;
            if (listados == 1 && caso == "el original vuelve")
                _lector.Documentos.Add(documento);
            if (listados == 2 && caso == "la autorización acaba")
                _lector.Autorizacion = _lector.Autorizacion! with { VigenteHoy = false };
        };

        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        listados.Should().Be(2);
        veredicto.Estado.Should().Be(caso == "sigue sin listarse" ? EstadoVeredictoInbound.Descartado : EstadoVeredictoInbound.EnVentana);
        veredicto.OriginalFaltaDesdeUtc.Should().Be(caso == "el original vuelve" ? null : desde);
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
        veredicto.OriginalFaltaDesdeUtc.Should().BeNull("sin autorización vigente la ausencia no está comprobada");
    }

    private static void FaltaDesdeHace(VeredictoInbound veredicto, TimeSpan intervalo) =>
        veredicto.AnotarOriginalAusente((Ahora - intervalo).UtcDateTime);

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
            new VeredictosQueryContextFalso(_veredictos.Lista), _veredictos, _descarte);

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
