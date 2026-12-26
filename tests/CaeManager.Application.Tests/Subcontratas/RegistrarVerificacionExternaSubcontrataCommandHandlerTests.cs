using CaeManager.Application.Common;
using CaeManager.Application.Subcontratas.Commands.RegistrarVerificacionExterna;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Subcontratas;
using FluentAssertions;
using Xunit;
using EmpresaRepositorioFalso = CaeManager.Application.Tests.Clientes.EmpresaRepositorioFalso;

namespace CaeManager.Application.Tests.Subcontratas;

/// <summary>
/// Revisión de Codex 2026-09-11: el handler comprobaba que Centro y
/// TipoDocumento existieran bajo el filtro de tenant, pero no que el Centro
/// perteneciera a una <see cref="RelacionEmpresarial"/> vigente de ESTA
/// Subcontrata — un usuario con gestión sobre una Subcontrata y el id de
/// cualquier otro Centro del tenant podía registrar una verificación ajena.
/// Mismo criterio que <c>CentrosSeleccionables</c> de
/// <c>ObtenerSupervisionSubcontrataQuery</c> (única fuente del selector de
/// Centro del drawer) en sus dos mitades —Relación Empresarial vigente y,
/// desde 2026-10-09, Centro al alcance de quien pregunta, que el comando
/// repite con el alcance de gestión— y que <c>_tiposVerificables</c> del
/// drawer para el tipo documental.
/// </summary>
public class RegistrarVerificacionExternaSubcontrataCommandHandlerTests
{
    private static (
        Empresa Subcontrata, Empresa Cliente, Centro Centro, TipoDocumento Tipo,
        EmpresaRepositorioFalso Subcontratas, EmpresasQueryContextFalso Empresas,
        CentrosQueryContextFalso Centros, TiposDocumentoQueryContextFalso Tipos)
        PrepararEscenario(bool relacionVigente = true, AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador)
    {
        var subcontrata = Empresa.CrearComoSubcontrata("Andamios del Sur S.L.", "B12345674", "Gestionada");
        var cliente = Empresa.CrearComoCliente("Industria Boreal S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var centro = new Centro(cliente.Id, Guid.NewGuid(), "Planta Norte");
        var tipo = new TipoDocumento("TC2", vigenciaMeses: null, aplicaVencimientoAutomatico: false, orden: 1, ambitoAplicacion: ambito);

        var subcontratas = new EmpresaRepositorioFalso();
        subcontratas.Agregar(subcontrata);

        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(cliente);
        var relacion = RelacionEmpresarial.Crear(subcontrata.Id, cliente.Id, DateTime.UtcNow.AddMonths(-6));
        if (!relacionVigente)
            relacion.Cerrar(DateTime.UtcNow.AddDays(-1));
        empresas.ListaRelacionesEmpresariales.Add(relacion);

        var centros = new CentrosQueryContextFalso();
        centros.ListaCentros.Add(centro);

        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);

        return (subcontrata, cliente, centro, tipo, subcontratas, empresas, centros, tipos);
    }

    private static RegistrarVerificacionExternaSubcontrataCommandHandler CrearHandler(
        EmpresaRepositorioFalso subcontratas, VerificacionExternaSubcontrataRepositorioFalso verificaciones,
        CentrosQueryContextFalso centros, EmpresasQueryContextFalso empresas, TiposDocumentoQueryContextFalso tipos,
        UnitOfWorkFalso unitOfWork, Guid? usuarioId = null) =>
        new(subcontratas, verificaciones, centros, empresas, tipos,
            new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(usuarioId ?? Guid.NewGuid()),
            new FileStorageServiceFalso().ConApunte(), unitOfWork);

    [Fact]
    public async Task Falla_cuando_el_centro_no_tiene_relacion_con_la_subcontrata()
    {
        var (subcontrata, _, _, tipo, subcontratas, empresas, centros, tipos) = PrepararEscenario();
        var centroAjeno = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Centro de otro cliente, sin relación con esta subcontrata");
        centros.ListaCentros.Add(centroAjeno);
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(subcontratas, verificaciones, centros, empresas, tipos, unitOfWork);

        var resultado = await handler.Handle(
            new RegistrarVerificacionExternaSubcontrataCommand(
                subcontrata.Id, centroAjeno.Id, tipo.Id, new DateOnly(2026, 1, 1), ResultadoVerificacionExterna.Valido, null, null),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("VerificacionExterna.CentroNoEncontrado");
        verificaciones.Verificaciones.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>P1-X2: un Centro sin gestión CAE no acredita nada, así que no admite verificaciones nuevas.</summary>
    [Fact]
    public async Task Falla_cuando_el_centro_no_requiere_gestion_cae()
    {
        var (subcontrata, _, centro, tipo, subcontratas, empresas, centros, tipos) = PrepararEscenario();
        centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(subcontratas, verificaciones, centros, empresas, tipos, unitOfWork);

        var resultado = await handler.Handle(
            new RegistrarVerificacionExternaSubcontrataCommand(
                subcontrata.Id, centro.Id, tipo.Id, new DateOnly(2026, 1, 1), ResultadoVerificacionExterna.Valido, null, null),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("VerificacionExterna.CentroSinGestionCae");
        verificaciones.Verificaciones.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Falla_cuando_la_relacion_con_el_centro_esta_cerrada()
    {
        var (subcontrata, _, centro, tipo, subcontratas, empresas, centros, tipos) = PrepararEscenario(relacionVigente: false);
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(subcontratas, verificaciones, centros, empresas, tipos, unitOfWork);

        var resultado = await handler.Handle(
            new RegistrarVerificacionExternaSubcontrataCommand(
                subcontrata.Id, centro.Id, tipo.Id, new DateOnly(2026, 1, 1), ResultadoVerificacionExterna.Valido, null, null),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("VerificacionExterna.CentroNoEncontrado");
        verificaciones.Verificaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Falla_cuando_el_tipo_documento_no_es_de_ambito_trabajador_ni_empresa()
    {
        var (subcontrata, _, centro, _, subcontratas, empresas, centros, tipos) = PrepararEscenario(ambito: AmbitoAplicacion.Cliente);
        var tipoDeCliente = tipos.ListaTiposDocumento[0];
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(subcontratas, verificaciones, centros, empresas, tipos, unitOfWork);

        var resultado = await handler.Handle(
            new RegistrarVerificacionExternaSubcontrataCommand(
                subcontrata.Id, centro.Id, tipoDeCliente.Id, new DateOnly(2026, 1, 1), ResultadoVerificacionExterna.Valido, null, null),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("VerificacionExterna.TipoNoEncontrado");
        verificaciones.Verificaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Registra_la_verificacion_cuando_el_centro_tiene_relacion_vigente_y_el_tipo_es_valido()
    {
        var (subcontrata, _, centro, tipo, subcontratas, empresas, centros, tipos) = PrepararEscenario();
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(subcontratas, verificaciones, centros, empresas, tipos, unitOfWork);

        var resultado = await handler.Handle(
            new RegistrarVerificacionExternaSubcontrataCommand(
                subcontrata.Id, centro.Id, tipo.Id, new DateOnly(2026, 1, 1), ResultadoVerificacionExterna.Valido, null, "Comprobado en portal"),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        verificaciones.Verificaciones.Should().ContainSingle(v => v.CentroId == centro.Id && v.TipoDocumentoId == tipo.Id);
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Registra_la_verificacion_aunque_el_tipo_no_este_exigido_en_ese_centro()
    {
        // Evidencia voluntaria: ObtenerSupervisionSubcontrataQuery conserva y
        // muestra verificaciones sobre tipos no exigidos por el Centro
        // (ResolucionTipoDocumentoCentro.Aplica = false) mientras haya un
        // hecho registrado — el drawer nunca restringe el selector de tipo a
        // "exigidos", así que el comando no debe hacerlo tampoco.
        var (subcontrata, _, centro, tipo, subcontratas, empresas, centros, tipos) = PrepararEscenario();
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(subcontratas, verificaciones, centros, empresas, tipos, unitOfWork);

        var resultado = await handler.Handle(
            new RegistrarVerificacionExternaSubcontrataCommand(
                subcontrata.Id, centro.Id, tipo.Id, new DateOnly(2026, 1, 1), ResultadoVerificacionExterna.NoEncontrado, null, null),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    /// <summary>
    /// REC-172, gemelo de REC-153/159 en Empresa: un usuario de portal tiene
    /// la Subcontrata en su cartera de LECTURA pero no en la de GESTIÓN — y
    /// registrar una verificación externa es un acto de gestión, no de
    /// lectura.
    /// </summary>
    [Fact]
    public async Task Usuario_de_portal_no_puede_registrar_una_verificacion_de_su_subcontrata()
    {
        var (subcontrata, _, centro, tipo, subcontratas, empresas, centros, tipos) = PrepararEscenario();
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new RegistrarVerificacionExternaSubcontrataCommandHandler(
            subcontratas, verificaciones, centros, empresas, tipos,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, subcontrataIdsVisibles: [subcontrata.Id], subcontrataIdsParaGestion: []),
            new CurrentUserServiceFalso(Guid.NewGuid()), new FileStorageServiceFalso().ConApunte(), unitOfWork);

        var resultado = await handler.Handle(
            new RegistrarVerificacionExternaSubcontrataCommand(
                subcontrata.Id, centro.Id, tipo.Id, new DateOnly(2026, 1, 1), ResultadoVerificacionExterna.Valido, null, null),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Subcontrata.NoEncontrada");
        verificaciones.Verificaciones.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Revisión puente 2026-10-09. Un Gestor CAE (o su Coordinador CAE) amparado por una
    /// Asignación de Operación acotada a un Cliente empresarial gestiona la Subcontrata —le
    /// llega por la Relación Empresarial con ese Cliente empresarial— pero no los Centros de
    /// OTRO Cliente empresarial al que la misma Subcontrata también sirve. La Relación
    /// Empresarial vigente con ese otro no basta: el Centro tiene que estar además al alcance
    /// de gestión de quien registra.
    ///
    /// La respuesta es la de «no existe», también cuando ese Centro no requiere gestión CAE:
    /// contestar «CentroSinGestionCae» confirmaría que el Centro existe y cómo está configurado.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Falla_como_centro_no_encontrado_cuando_el_Centro_no_esta_al_alcance_de_gestion_de_quien_registra(bool sinGestionCae)
    {
        var (subcontrata, _, centroAlAlcance, tipo, subcontratas, empresas, centros, tipos) = PrepararEscenario();
        var centroFueraDeAlcance = AgregarCentroDeOtroClienteEmpresarialConRelacionVigente(subcontrata, empresas, centros);
        if (sinGestionCae)
            centroFueraDeAlcance.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new RegistrarVerificacionExternaSubcontrataCommandHandler(
            subcontratas, verificaciones, centros, empresas, tipos,
            GestionAcotadaAlCentro(subcontrata, centroAlAlcance),
            new CurrentUserServiceFalso(Guid.NewGuid()), new FileStorageServiceFalso().ConApunte(), unitOfWork);

        var resultado = await handler.Handle(
            new RegistrarVerificacionExternaSubcontrataCommand(
                subcontrata.Id, centroFueraDeAlcance.Id, tipo.Id, new DateOnly(2026, 1, 1), ResultadoVerificacionExterna.Valido, null, null),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("VerificacionExterna.CentroNoEncontrado");
        verificaciones.Verificaciones.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Control del anterior: con el mismo alcance acotado, el Centro que sí gestiona se sigue pudiendo verificar.</summary>
    [Fact]
    public async Task Registra_la_verificacion_en_el_Centro_que_si_esta_al_alcance_de_gestion_de_quien_registra()
    {
        var (subcontrata, _, centroAlAlcance, tipo, subcontratas, empresas, centros, tipos) = PrepararEscenario();
        AgregarCentroDeOtroClienteEmpresarialConRelacionVigente(subcontrata, empresas, centros);
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new RegistrarVerificacionExternaSubcontrataCommandHandler(
            subcontratas, verificaciones, centros, empresas, tipos,
            GestionAcotadaAlCentro(subcontrata, centroAlAlcance),
            new CurrentUserServiceFalso(Guid.NewGuid()), new FileStorageServiceFalso().ConApunte(), unitOfWork);

        var resultado = await handler.Handle(
            new RegistrarVerificacionExternaSubcontrataCommand(
                subcontrata.Id, centroAlAlcance.Id, tipo.Id, new DateOnly(2026, 1, 1), ResultadoVerificacionExterna.Valido, null, null),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        verificaciones.Verificaciones.Should().ContainSingle().Which.CentroId.Should().Be(centroAlAlcance.Id);
    }

    [Theory]
    [InlineData("evidencia.pdf", "MZejecutable", false)]
    [InlineData("evidencia.pdf", "", false)]
    [InlineData("evidencia.pdf", "%PDF-1.7\n%%EOF", true)]
    [InlineData("evidencia.exe", "%PDF-1.7\n%%EOF", false)]
    [InlineData("evidencia.docx", "PK\u0003\u0004resto", false)]
    [InlineData("evidencia.png", "%PDF-1.7\n%%EOF", false)]
    public async Task Comprueba_la_extension_y_la_firma_antes_de_guardar_la_evidencia(string nombre, string contenido, bool valido)
    {
        var (subcontrata, _, centro, tipo, subcontratas, empresas, centros, tipos) = PrepararEscenario();
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var almacenamiento = new FileStorageServiceFalso();
        var apuntes = new RegistroArchivosPendientesFalso();
        var handler = new RegistrarVerificacionExternaSubcontrataCommandHandler(
            subcontratas, verificaciones, centros, empresas, tipos, new AlcanceDatosServiceFalso(),
            new CurrentUserServiceFalso(Guid.NewGuid()), almacenamiento.ConApunte(apuntes), unitOfWork);

        var bytes = System.Text.Encoding.Latin1.GetBytes(contenido);
        if (valido)
        {
            using var pdf = new PdfSharp.Pdf.PdfDocument();
            pdf.AddPage();
            using var flujo = new MemoryStream();
            pdf.Save(flujo);
            bytes = flujo.ToArray();
        }

        var resultado = await handler.Handle(new RegistrarVerificacionExternaSubcontrataCommand(
            subcontrata.Id, centro.Id, tipo.Id, DiaDeNegocio.Hoy(), ResultadoVerificacionExterna.Valido,
            null, null, bytes, nombre), CancellationToken.None);

        resultado.EsExitoso.Should().Be(valido);
        almacenamiento.ArchivosGuardados.Should().Be(valido ? 1 : 0);
        apuntes.Apuntadas.Select(a => a.Clave).Should().Equal(verificaciones.Verificaciones.Select(v => v.EvidenciaArchivoRuta!));
        verificaciones.Verificaciones.Should().HaveCount(valido ? 1 : 0);
        unitOfWork.VecesGuardado.Should().Be(valido ? 1 : 0);
        if (!valido)
            resultado.Error.Codigo.Should().Be("VerificacionExterna.EvidenciaFormatoNoValido");
    }
    [Theory]
    [InlineData("es-ES", "La evidencia debe ser un PDF, JPG o PNG válido")]
    [InlineData("ca-ES", "L'evidència ha de ser un PDF, JPG o PNG vàlid")]
    public async Task Localiza_el_error_de_la_evidencia_en_el_comando(string cultura, string mensaje)
    {
        var (subcontrata, _, centro, tipo, subcontratas, empresas, centros, tipos) = PrepararEscenario();
        var verificaciones = new VerificacionExternaSubcontrataRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(subcontratas, verificaciones, centros, empresas, tipos, unitOfWork);
        var culturaAnterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            var resultado = await handler.Handle(new RegistrarVerificacionExternaSubcontrataCommand(
                subcontrata.Id, centro.Id, tipo.Id, DiaDeNegocio.Hoy(), ResultadoVerificacionExterna.Valido,
                null, null, "MZejecutable"u8.ToArray(), "evidencia.pdf"), CancellationToken.None);

            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Codigo.Should().Be("VerificacionExterna.EvidenciaFormatoNoValido");
            resultado.Error.Mensaje.Should().StartWith(mensaje);
            verificaciones.Verificaciones.Should().BeEmpty();
            unitOfWork.VecesGuardado.Should().Be(0);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = culturaAnterior;
        }
    }
    private static Centro AgregarCentroDeOtroClienteEmpresarialConRelacionVigente(
        Empresa subcontrata, EmpresasQueryContextFalso empresas, CentrosQueryContextFalso centros)
    {
        var otroClienteEmpresarial = Empresa.CrearComoCliente("Otro Cliente S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var centro = new Centro(otroClienteEmpresarial.Id, Guid.NewGuid(), "Planta de otro Cliente");
        empresas.ListaEmpresas.Add(otroClienteEmpresarial);
        empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(subcontrata.Id, otroClienteEmpresarial.Id, DateTime.UtcNow.AddMonths(-6)));
        centros.ListaCentros.Add(centro);
        return centro;
    }

    /// <summary>Gestiona la Subcontrata, pero de los Centros solo el indicado (lista explícita, no null).</summary>
    private static AlcanceDatosServiceFalso GestionAcotadaAlCentro(Empresa subcontrata, Centro centro) =>
        new(tieneAccesoTotal: false, subcontrataIdsVisibles: [subcontrata.Id], centroIdsVisibles: [centro.Id]);
}
