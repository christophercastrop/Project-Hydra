using CaeManager.Application.Common;
using CaeManager.Application.Plantillas.Commands.AgregarVersionPlantilla;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Plantillas;

public class AgregarVersionPlantillaCommandHandlerTests
{
    private static (PlantillaDocumentoRepositorioFalso Plantillas, PlantillaDocumentoVersionRepositorioFalso Versiones, PlantillaDocumento Plantilla)
        ConstruirPlantillaConVersionConfirmada(byte[] contenidoVersionUno, IEnumerable<PlantillaElemento>? elementos = null)
    {
        var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Ficha", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfVisual, Guid.NewGuid());
        var plantillas = new PlantillaDocumentoRepositorioFalso();
        plantillas.Agregar(plantilla);

        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(contenidoVersionUno));
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "url1.pdf", hash);
        version.EstablecerElementos(elementos ?? [new PlantillaElemento(version.Id, TipoElementoPlantilla.Texto, 1, 10, 20, 100, 15, "CIF", FuenteDatoPlantilla.EmpresaCif)]);
        version.Confirmar(Guid.NewGuid(), DateTime.UtcNow);
        var versiones = new PlantillaDocumentoVersionRepositorioFalso();
        versiones.Agregar(version);

        plantilla.EstablecerVersionActual(version.Id);

        return (plantillas, versiones, plantilla);
    }

    [Fact]
    public async Task Rechaza_pdf_con_firma_de_ejecutable()
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada("%PDF-anterior"u8.ToArray());
        var almacenamiento = new FileStorageServiceFalso();
        var handler = new AgregarVersionPlantillaCommandHandler(plantillas, versiones, almacenamiento.ConApunte(), new MedidorPaginasPdfFalso(),
            new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);
        var resultado = await handler.Handle(new AgregarVersionPlantillaCommand(plantilla.Id, "MZ"u8.ToArray(), "nueva.pdf"), CancellationToken.None);
        resultado.Error.Codigo.Should().Be("Plantilla.ArchivoNoValido");
        almacenamiento.ArchivosGuardados.Should().Be(0);
    }

    [Theory]
    [InlineData("nueva.png")] // imagen con firma PNG válida: es un documento admitido, pero una plantilla es solo PDF
    [InlineData("nueva.docx")]
    public async Task Rechaza_una_plantilla_que_no_es_pdf_aunque_su_firma_coincida_con_su_extension(string nombre)
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada("%PDF-anterior"u8.ToArray());
        var almacenamiento = new FileStorageServiceFalso();
        var handler = new AgregarVersionPlantillaCommandHandler(plantillas, versiones, almacenamiento.ConApunte(), new MedidorPaginasPdfFalso(),
            new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);
        byte[] contenido = nombre.EndsWith(".png", StringComparison.Ordinal)
            ? [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00]
            : [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00];

        var resultado = await handler.Handle(new AgregarVersionPlantillaCommand(plantilla.Id, contenido, nombre), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Plantilla.ArchivoNoValido");
        almacenamiento.ArchivosGuardados.Should().Be(0);
    }

    [Fact]
    public async Task Crea_una_nueva_version_con_el_siguiente_numero()
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada([1, 2, 3]);
        var handler = new AgregarVersionPlantillaCommandHandler(
            plantillas, versiones, new FileStorageServiceFalso().ConApunte(), new MedidorPaginasPdfFalso(), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        var resultado = await handler.Handle(
            new AgregarVersionPlantillaCommand(plantilla.Id, "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        versiones.Lista.Should().HaveCount(2);
        var nueva = versiones.Lista.Single(v => v.Id == resultado.Valor.PlantillaDocumentoVersionId);
        nueva.NumeroVersion.Should().Be(2);
        nueva.EstadoConfiguracion.Should().Be(EstadoConfiguracionPlantilla.PendienteRevision);
    }

    [Fact]
    public async Task Copia_los_elementos_de_la_version_actual()
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada([1, 2, 3]);
        var handler = new AgregarVersionPlantillaCommandHandler(
            plantillas, versiones, new FileStorageServiceFalso().ConApunte(), new MedidorPaginasPdfFalso(), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        var resultado = await handler.Handle(
            new AgregarVersionPlantillaCommand(plantilla.Id, "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None);

        var nueva = versiones.Lista.Single(v => v.Id == resultado.Valor.PlantillaDocumentoVersionId);
        nueva.Elementos.Should().ContainSingle(e => e.EtiquetaVisible == "CIF" && e.FuenteDato == FuenteDatoPlantilla.EmpresaCif);
    }

    [Fact]
    public async Task Detecta_cuando_el_archivo_es_identico_a_la_version_actual()
    {
        var contenido = "%PDF-igual"u8.ToArray();
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada(contenido);
        var handler = new AgregarVersionPlantillaCommandHandler(
            plantillas, versiones, new FileStorageServiceFalso().ConApunte(), new MedidorPaginasPdfFalso(), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        var resultado = await handler.Handle(
            new AgregarVersionPlantillaCommand(plantilla.Id, contenido, "identico.pdf"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.ArchivoIdenticoAVersionAnterior.Should().BeTrue();
    }

    [Fact]
    public async Task No_marca_identico_cuando_el_archivo_cambio()
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada([1, 2, 3]);
        var handler = new AgregarVersionPlantillaCommandHandler(
            plantillas, versiones, new FileStorageServiceFalso().ConApunte(), new MedidorPaginasPdfFalso(), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        var resultado = await handler.Handle(
            new AgregarVersionPlantillaCommand(plantilla.Id, "%PDF-distinto"u8.ToArray(), "distinto.pdf"), CancellationToken.None);

        resultado.Valor.ArchivoIdenticoAVersionAnterior.Should().BeFalse();
    }

    [Fact]
    public async Task Devuelve_fallo_si_la_plantilla_no_existe()
    {
        var handler = new AgregarVersionPlantillaCommandHandler(
            new PlantillaDocumentoRepositorioFalso(), new PlantillaDocumentoVersionRepositorioFalso(),
            new FileStorageServiceFalso().ConApunte(), new MedidorPaginasPdfFalso(), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        var resultado = await handler.Handle(
            new AgregarVersionPlantillaCommand(Guid.NewGuid(), [1], "nueva.pdf"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Plantilla.NoEncontrada");
    }

    /// <summary>
    /// Auditoría de seguridad del módulo (2026-08-30), pendiente 3.5: dos
    /// altas de versión concurrentes sobre la misma plantilla pueden calcular
    /// el mismo siguienteNumeroVersion — la restricción única de BD lo
    /// traduce en un DbUpdateException (no de concurrencia optimista, dos
    /// inserts nuevos) que antes llegaba sin traducir al llamador.
    /// </summary>
    [Fact]
    public async Task Conflicto_de_numero_de_version_devuelve_fallo_legible_en_vez_de_reventar()
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada([1, 2, 3]);
        var unitOfWork = new UnitOfWorkFalso { ExcepcionAlGuardar = new DbUpdateException("índice único violado") };
        var handler = new AgregarVersionPlantillaCommandHandler(
            plantillas, versiones, new FileStorageServiceFalso().ConApunte(), new MedidorPaginasPdfFalso(), new AlcanceDatosServiceFalso(), unitOfWork, NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        var resultado = await handler.Handle(
            new AgregarVersionPlantillaCommand(plantilla.Id, "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Plantilla.VersionEnConflicto");
    }

    /// <summary>
    /// El choque puede ser con la versión que esta misma petición ya había confirmado antes de perder la conexión: el archivo
    /// sería el suyo. La clave se apunta siempre. El archivo se conserva si la versión consta.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Conflicto_de_numero_de_version_conserva_el_apunte_y_solo_borra_si_no_consta(bool consta, int archivos)
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada([1, 2, 3]);
        var unitOfWork = new UnitOfWorkFalso { ExcepcionAlGuardar = new DbUpdateException("índice único violado") };
        var almacenamiento = new FileStorageServiceFalso();
        versiones.Consta = () => consta;
        var apuntes = new RegistroArchivosPendientesFalso();
        var handler = new AgregarVersionPlantillaCommandHandler(
            plantillas, versiones, almacenamiento.ConApunte(apuntes), new MedidorPaginasPdfFalso(), new AlcanceDatosServiceFalso(), unitOfWork, NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        await handler.Handle(
            new AgregarVersionPlantillaCommand(plantilla.Id, "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None);

        almacenamiento.ArchivosGuardados.Should().Be(archivos);
        apuntes.Apuntadas.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_la_version_consta_en_la_base_o_no_se_puede_comprobar_su_archivo_se_conserva()
    {
        foreach (var consta in new Func<bool>[] { () => true, () => throw new TimeoutException("sin conexión") })
        {
            var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada([1, 2, 3]);
            versiones.Consta = consta;
            var almacenamiento = new FileStorageServiceFalso();
            var apuntes = new RegistroArchivosPendientesFalso();
            var handler = new AgregarVersionPlantillaCommandHandler(
                plantillas, versiones, almacenamiento.ConApunte(apuntes), new MedidorPaginasPdfFalso(), new AlcanceDatosServiceFalso(),
                new UnitOfWorkFalso { ExcepcionAlGuardar = new DbUpdateException("clave repetida") },
                NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

            var resultado = await handler.Handle(
                new AgregarVersionPlantillaCommand(plantilla.Id, "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None);

            resultado.Error.Codigo.Should().Be("Plantilla.VersionEnConflicto");
            almacenamiento.ArchivosGuardados.Should().Be(1);
            var apunte = apuntes.Apuntadas.Should().ContainSingle().Which;
            almacenamiento.TenantId.Should().Be(apunte.TenantId);
            apunte.Clave.Should().Be(versiones.Lista.Single(v => v.NumeroVersion == 2).ArchivoOriginalUrl);
        }
    }

    [Fact]
    public async Task Sin_poder_apuntar_el_archivo_no_se_crea_la_version()
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada([1, 2, 3]);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new AgregarVersionPlantillaCommandHandler(
            plantillas, versiones, new FileStorageServiceFalso().ConApunte(new RegistroArchivosPendientesFalso { Fallo = new IOException() }), new MedidorPaginasPdfFalso(),
            new AlcanceDatosServiceFalso(), unitOfWork, NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        await Assert.ThrowsAsync<IOException>(() => handler.Handle(
            new AgregarVersionPlantillaCommand(plantilla.Id, "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None));

        versiones.Lista.Should().ContainSingle();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_aviso_del_blob_que_no_se_pudo_limpiar_identifica_la_plantilla_sin_revelar_la_clave()
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada([1, 2, 3]);
        var unitOfWork = new UnitOfWorkFalso { ExcepcionAlGuardar = new DbUpdateException("índice único violado") };
        var almacenamiento = new FileStorageServiceFalso
        {
            ExcepcionAlEliminar = new IOException("Acceso denegado a falso-1-nueva.pdf"),
        };
        versiones.Consta = () => false;
        var apuntes = new RegistroArchivosPendientesFalso();
        var registro = new RegistroDeAvisos<AgregarVersionPlantillaCommandHandler>();
        var handler = new AgregarVersionPlantillaCommandHandler(
            plantillas, versiones, almacenamiento.ConApunte(apuntes), new MedidorPaginasPdfFalso(), new AlcanceDatosServiceFalso(), unitOfWork, registro);

        var resultado = await handler.Handle(
            new AgregarVersionPlantillaCommand(plantilla.Id, "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Plantilla.VersionEnConflicto", "el fallo real sigue siendo el conflicto de versión");
        almacenamiento.ArchivosGuardados.Should().Be(1);
        apuntes.Apuntadas.Should().ContainSingle();
        var aviso = registro.Entradas.Should().ContainSingle().Subject;
        aviso.Nivel.Should().Be(LogLevel.Warning);
        aviso.Texto.Should().Be($"No se pudo eliminar el blob huérfano de la plantilla {plantilla.Id} tras un conflicto de versión (IOException).");
    }

    /// <summary>Un choque de concurrencia optimista (DbUpdateConcurrencyException) no es el caso de esta pieza — debe seguir propagando para que ConcurrenciaBehavior lo traduzca, no confundirse con el conflicto de número de versión.</summary>
    [Fact]
    public async Task Concurrencia_optimista_no_la_captura_el_handler()
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada([1, 2, 3]);
        var unitOfWork = new UnitOfWorkFalso { ExcepcionAlGuardar = new DbUpdateConcurrencyException("token de versión distinto") };
        var handler = new AgregarVersionPlantillaCommandHandler(
            plantillas, versiones, new FileStorageServiceFalso().ConApunte(), new MedidorPaginasPdfFalso(), new AlcanceDatosServiceFalso(), unitOfWork, NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => handler.Handle(
            new AgregarVersionPlantillaCommand(plantilla.Id, "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None));
    }

    /// <summary>Guardada, la plantilla no se podría configurar ni usar: se rechaza antes de tocar el almacenamiento.</summary>
    [Fact]
    public async Task Un_pdf_que_no_se_puede_abrir_no_llega_a_guardarse()
    {
        var (plantillas, versiones, plantilla) = ConstruirPlantillaConVersionConfirmada([1, 2, 3]);
        var almacenamiento = new FileStorageServiceFalso();
        var handler = new AgregarVersionPlantillaCommandHandler(plantillas, versiones, almacenamiento.ConApunte(), new MedidorPaginasPdfFalso(ilegible: true),
            new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        var resultado = await handler.Handle(
            new AgregarVersionPlantillaCommand(plantilla.Id, "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ErroresPlantillaPdf.ArchivoNoValido);
        almacenamiento.ArchivosGuardados.Should().Be(0);
        versiones.Lista.Should().ContainSingle("la versión anterior sigue siendo la única");
    }

    /// <summary>Abrir el PDF cuesta un proceso: quien no alcanza la plantilla no lo provoca.</summary>
    [Fact]
    public async Task Fuera_del_alcance_no_se_abre_el_pdf()
    {
        var medidor = new MedidorPaginasPdfFalso();
        var handler = new AgregarVersionPlantillaCommandHandler(new PlantillaDocumentoRepositorioFalso(), new PlantillaDocumentoVersionRepositorioFalso(),
            new FileStorageServiceFalso().ConApunte(), medidor, new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);

        var resultado = await handler.Handle(
            new AgregarVersionPlantillaCommand(Guid.NewGuid(), "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Plantilla.NoEncontrada");
        medidor.VecesLlamado.Should().Be(0);
    }
}
