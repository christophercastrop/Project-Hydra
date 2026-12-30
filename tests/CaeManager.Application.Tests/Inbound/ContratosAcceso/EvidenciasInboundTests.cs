using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Inbound.Requisitos;
using System.Security.Cryptography;
using System.Transactions;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Registro, cambios de estado y lectura de las copias de evidencia validada de Inbound M1 (PR 4) dentro del Tenant del
/// Cliente empresarial. Lo que se prueba aquí: la autoridad es la de <see cref="LecturaInboundAutoridad"/> y lo que no
/// pasa responde «no encontrado» sin llegar al lector; el lector y la copia del binario ocurren antes del único guardado
/// y sin transacción ambiental; la copia va al almacenamiento del Tenant del Cliente empresarial con su SHA-256; y una
/// evidencia de «solo conclusión de aptitud» nunca abre ni copia el binario. Lo que la base garantiza (RLS, CHECK,
/// privilegios, excepción de salud) lo prueba EvidenciasInboundBajoRuntimeTests.
/// </summary>
public partial class EvidenciasInboundTests
{
    private readonly Requisitos.PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly List<Domain.Inbound.Requisitos.AjusteRequisitoContrato> _ajustes = [];
    private static readonly byte[] Contenido = [0x25, 0x50, 0x44, 0x46, 0x2D, 1, 2, 3];

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly List<string> _orden = [];
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly LectorFalso _lector;
    private readonly SerializacionFechasFalsa _serializacionFechas;
    private readonly AlmacenOriginalesInboundFalso _originales;
    private readonly AlmacenDelTenantFalso _almacen;
    private readonly RepositorioFalso _repositorio = new();
    private readonly RegistroFalso _registro = new();
    private readonly UnidadDeTrabajoFalsa _unidad;
    private readonly ContratoAcceso _contrato;
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly Centro _centro;
    private readonly TipoDocumento _tipoFormacion;
    private readonly TipoDocumento _tipoAptitud;
    private readonly TipoDocumento _tipoEmpresa;
    private readonly Guid _documento = Guid.NewGuid();
    private readonly string _referenciaOriginal;

    public EvidenciasInboundTests()
    {
        _lector = new LectorFalso(_orden);
        _serializacionFechas = new SerializacionFechasFalsa(_lector);
        _originales = new AlmacenOriginalesInboundFalso(_orden);
        _almacen = new AlmacenDelTenantFalso(_orden);
        _unidad = new UnidadDeTrabajoFalsa(_orden);

        var empresa = new Empresa("Contratista de prueba", "B12345674");
        _empresas.ListaEmpresas.Add(empresa);
        _centro = new Centro(_cliente, _cliente, nombre: "Planta Zaragoza Norte", codigoCentro: "ZGZ-N",
            direccion: "Polígono de prueba, 1", contacto: null, contratoVigenteHasta: null);
        _centros.ListaCentros.Add(_centro);
        _contrato = ContratoAcceso.Crear(_cliente, _centro.Id, empresa.Id, new DateOnly(2026, 3, 1), null, null);
        _contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(_contrato);

        _tipoFormacion = new TipoDocumento("Formación PRL", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipoAptitud = new TipoDocumento("Certificado de aptitud médica", 12, aplicaVencimientoAutomatico: true, orden: 2,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
        _tipoAptitud.EstablecerSoloConclusionAptitud(true);
        _tipoEmpresa = new TipoDocumento("Seguro de responsabilidad civil", 12, aplicaVencimientoAutomatico: true, orden: 3,
            AmbitoAplicacion.Empresa, sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        _tipos.ListaTiposDocumento.AddRange([_tipoFormacion, _tipoAptitud, _tipoEmpresa]);

        _referenciaOriginal = $"{_tenantContratista:N}/original.pdf";
        _originales.Archivos[(_tenantContratista, _referenciaOriginal)] = Contenido;
        _lector.Referencia = _referenciaOriginal;
        _lector.TenantPropietario = _tenantContratista;
        _lector.Documentos.Add(Documento(_documento, soloConclusion: false));
        _pedidosComunes = CrearPedidosComunes();
    }

    private static readonly FechasDocumentoVistas FechasDelOriginal = new(new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1));

    private static DocumentoInboundDto Documento(Guid id, bool soloConclusion, string? dni = "12345678Z", bool deTrabajador = true) =>
        new(id, deTrabajador ? Guid.NewGuid() : null, deTrabajador ? "Ana" : null, deTrabajador ? "Pérez" : null,
            deTrabajador ? dni : null, "Tipo del original", FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento,
            EstadoVigenciaDocumento.VenceEnFecha, soloConclusion, SubidoPorQuienLee: false,
            SubidoUtc: new DateTime(2026, 3, 2, 9, 30, 0, DateTimeKind.Utc));

    private RegistrarEvidenciaInboundCommandHandler Registrar(string? rol = "GestorCae", Guid? clienteVisible = null, ActorAuditoria? actor = null, ICurrentUserService? usuario = null, TimeProvider? reloj = null) =>
        new(_contratos, PlantillasLeidas(), _tipos, _empresas, Alcance(clienteVisible ?? _cliente), usuario ?? new UsuarioFijo(_gestor, rol), _lector, _originales,
            _almacen, _repositorio, _unidad, reloj ?? new RelojFijo(new DateTimeOffset(2026, 10, 23, 9, 0, 0, TimeSpan.Zero)),
            new EvidenciasQueryContextFalso(_repositorio.Agregadas), _registro, new AutorizacionInboundQuePermite(),
            new ActorFijo(actor ?? SinImpersonacion), _serializacionFechas, new VeredictosQueryContextFalso(_veredictos.Lista), _veredictos, _descarte);

    private ValidarEvidenciaInboundCommandHandler Revalidar(ActorAuditoria? actor = null) =>
        new(_repositorio, _contratos, Alcance(_cliente), new UsuarioConRol("GestorCae"), _unidad,
            new RelojFijo(new DateTimeOffset(2026, 10, 24, 9, 0, 0, TimeSpan.Zero)), new AutorizacionInboundQuePermite(),
            _serializacionFechas, new ActorFijo(actor ?? SinImpersonacion));

    private static readonly ActorAuditoria SinImpersonacion = ActorAuditoria.Normal(Guid.NewGuid());

    // Hoy no existe (ActorAuditoriaDesdeSesion deja el Usuario simulado en null); es la forma que tendrá: el Actor real
    // detrás del teclado y el Usuario simulado como usuario efectivo.
    private static readonly ActorAuditoria ConImpersonacion = new(Guid.NewGuid(), Guid.NewGuid(), TipoViaAcceso.Normal, null);

    private void MarcarSubidoPorQuienLee() =>
        _lector.Documentos[0] = _lector.Documentos[0] with { SubidoPorQuienLee = true };

    private static AlcanceDatosServiceFalso Alcance(Guid clienteVisible) =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [clienteVisible]);

    private RegistrarEvidenciaInboundCommand Comando(TipoDocumento? tipo = null, ConclusionAptitud? conclusion = null, Guid? documento = null) =>
        new(_contrato.Id, documento ?? _documento, (tipo ?? _tipoFormacion).Id, conclusion, FechasDelOriginal,
            HuellaVista: HuellaDelContenido)
        {
            Visualizacion = new(_gestor, documento ?? _documento, HuellaDelContenido),
            IdentidadVista = new(_lector.Documentos.FirstOrDefault(d => d.DocumentoId == (documento ?? _documento))?.TrabajadorDni)
        };

    [Fact]
    public async Task Una_evidencia_no_medica_copia_el_original_al_almacenamiento_del_Tenant_del_Cliente_empresarial_con_su_huella()
    {
        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
        evidencia.Id.Should().Be(resultado.Valor);
        _originales.Aperturas.Should().Equal([(_tenantContratista, _referenciaOriginal)],
            "el original se abre con la carpeta y la clave de su Tenant propietario, el del contrato");
        var copia = _almacen.Guardados.Should().ContainSingle().Subject;
        copia.Contenido.Should().Equal(Contenido);
        evidencia.ArchivoUrl.Should().Be(copia.Referencia).And.NotBe(_referenciaOriginal,
            "la evidencia apunta a la copia del Tenant del Cliente empresarial, nunca al original");
        evidencia.HuellaSha256.Should().Be(Convert.ToHexString(SHA256.HashData(Contenido)).ToLowerInvariant());
        (evidencia.TenantOrigenId, evidencia.DocumentoOrigenId, evidencia.AutorizacionId, evidencia.ContratoAccesoId)
            .Should().Be((_tenantContratista, _documento, _lector.Autorizacion!.AutorizacionId, _contrato.Id));
        (evidencia.SujetoNombre, evidencia.SujetoDocumentoIdentidad).Should().Be(("Ana Pérez", "12345678Z"));
        evidencia.TipoDocumentoId.Should().Be(_tipoFormacion.Id);
    }

    [Fact]
    public async Task El_lector_y_la_copia_ocurren_antes_del_unico_guardado_y_sin_transaccion_ambiental()
    {
        await Registrar().Handle(Comando(), CancellationToken.None);

        _orden.Should().Equal("Autorizacion", "Documentos", "Archivo", "AbrirOriginal", "GuardarCopia", "Documentos", "SaveChanges");
        _lector.HabiaTransaccionAmbiental.Should().BeFalse(
            "cada lectura deja su traza en el Tenant propietario; dentro de una transacción un rollback la borraría");
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto)]
    [InlineData(ConclusionAptitud.AptoConRestricciones)]
    [InlineData(ConclusionAptitud.NoApto)]
    public async Task Una_evidencia_de_solo_conclusion_guarda_la_conclusion_y_la_copia_del_certificado(ConclusionAptitud conclusion)
    {
        _lector.Documentos[0] = _lector.Documentos[0] with { SoloConclusionAptitud = true };

        var resultado = await Registrar().Handle(Comando(_tipoAptitud, conclusion), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
        evidencia.SoloConclusionAptitud.Should().BeTrue();
        evidencia.ConclusionAptitud.Should().Be(conclusion);
        var copia = _almacen.Guardados.Should().ContainSingle().Subject;
        copia.Contenido.Should().Equal(Contenido);
        evidencia.ArchivoUrl.Should().Be(copia.Referencia).And.NotBe(_referenciaOriginal);
        evidencia.HuellaSha256.Should().Be(Convert.ToHexString(SHA256.HashData(Contenido)).ToLowerInvariant());
        (evidencia.SujetoNombre, evidencia.SujetoDocumentoIdentidad).Should().Be(("Ana Pérez", "12345678Z"));
        _originales.Aperturas.Should().Equal([(_tenantContratista, _referenciaOriginal)]);
        _almacen.Eliminados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_certificado_sin_archivo_no_se_valida_solo_con_la_conclusion()
    {
        _lector.Documentos[0] = _lector.Documentos[0] with { SoloConclusionAptitud = true };
        _lector.Referencia = null;

        var resultado = await Registrar().Handle(Comando(_tipoAptitud, ConclusionAptitud.Apto), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.OriginalSinArchivo);
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_marca_del_original_cambia_durante_la_copia_no_se_guarda_y_la_copia_se_elimina(bool eraCertificado)
    {
        _lector.Documentos[0] = _lector.Documentos[0] with { SoloConclusionAptitud = eraCertificado };
        // En la base, un tipo de salud que pierde la marca sale de la lectura: no queda fila que listar ni que bloquear.
        _almacen.DespuesDeCopiar = () =>
        {
            if (eraCertificado) _lector.Documentos.Clear();
            else _lector.Documentos[0] = _lector.Documentos[0] with { SoloConclusionAptitud = true };
        };
        var comando = eraCertificado ? Comando(_tipoAptitud, ConclusionAptitud.Apto) : Comando();

        var resultado = await Registrar().Handle(comando, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(eraCertificado ? EvidenciaInboundErrores.NoEncontrada.Codigo : ConcurrenciaOptimista.CodigoConflicto);
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Eliminados.Should().Equal(_almacen.Guardados.Should().ContainSingle().Which.Referencia);
    }

    [Fact]
    public async Task Con_la_marca_en_un_solo_tipo_no_se_copia_nada_y_se_explica_que_hacer()
    {
        var certificado = Guid.NewGuid();
        _lector.Documentos.Add(Documento(certificado, soloConclusion: true));

        foreach (var conclusion in new ConclusionAptitud?[] { null, ConclusionAptitud.Apto })
        {
            (await Registrar().Handle(Comando(_tipoFormacion, conclusion, certificado), CancellationToken.None))
                .Error.Should().Be(EvidenciaInboundErrores.CertificadoSinTipoPropio);
            (await Registrar().Handle(Comando(_tipoAptitud, conclusion), CancellationToken.None))
                .Error.Should().Be(EvidenciaInboundErrores.CertificadoSinTipoDeOrigen);
        }

        EvidenciaInboundErrores.CertificadoSinTipoPropio.Mensaje.Should().Contain("Soporte TALVEG");
        EvidenciaInboundErrores.CertificadoSinTipoDeOrigen.Mensaje.Should().Contain("Certificado de aptitud médica");
        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().NotContain("Archivo");
        _almacen.Guardados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_certificado_solo_se_valida_si_el_archivo_es_el_que_se_descargo_al_elegir_la_conclusion()
    {
        _lector.Documentos[0] = _lector.Documentos[0] with { SoloConclusionAptitud = true };
        var comando = Comando(_tipoAptitud, ConclusionAptitud.Apto);

        (await Registrar().Handle(comando with { HuellaVista = null }, CancellationToken.None))
            .Error.Should().Be(EvidenciaInboundErrores.OriginalNoExaminado);
        _lector.Llamadas.Should().NotContain("Archivo", "quien no lo ha abierto no deja una apertura en el Tenant TEC");

        // La firma en campo cambia el archivo y conserva las fechas: el examinado ya no es el que se copiaría.
        _originales.Archivos[(_tenantContratista, _referenciaOriginal)] = "%PDF firmado"u8.ToArray();
        (await Registrar().Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.OriginalNoExaminado);
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Eliminados.Should().Equal(_almacen.Guardados.Select(g => g.Referencia), "no queda copia sin evidencia");

        EvidenciaInboundErrores.OriginalNoExaminado.Mensaje.Should().Contain("vuelve a elegir la conclusión");
    }

    [Fact]
    public async Task La_conclusion_sobra_en_un_tipo_no_medico_y_falta_en_uno_medico()
    {
        (await Registrar().Handle(Comando(_tipoFormacion, ConclusionAptitud.Apto), CancellationToken.None))
            .Error.Should().Be(EvidenciaInboundErrores.ConclusionSobra);
        _lector.Documentos[0] = _lector.Documentos[0] with { SoloConclusionAptitud = true };
        (await Registrar().Handle(Comando(_tipoAptitud), CancellationToken.None))
            .Error.Should().Be(EvidenciaInboundErrores.FaltaConclusion);
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_evidencia_de_solo_conclusion_sin_documento_de_identidad_no_se_registra()
    {
        var documento = Guid.NewGuid();
        _lector.Documentos.Add(Documento(documento, soloConclusion: true, dni: null));

        var resultado = await Registrar().Handle(Comando(_tipoAptitud, ConclusionAptitud.Apto, documento), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.SinDocumentoIdentidad);
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_veredicto_manual_conserva_el_periodo_exigido_al_decidir_sin_otra_apertura()
    {
        // El periodo solo se fija si todos los niveles que piden el tipo dicen el mismo.
        SinPedidosComunes();
        var tenant = Guid.NewGuid();
        _tipoEmpresa.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.Rnt);
        var plantilla = PlantillaRequisitos.ParaCentro(_centro.Id);
        var requisito = plantilla.AnadirRequisito(_tipoEmpresa, null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, true, null,
            DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec)
        {
            PeriodoLiquidacionSombra = new(PerfilDocumentoOficial.Rnt, 1)
        });
        foreach (var entidad in new EntidadConTenant[] { _contrato, _tipoEmpresa, plantilla, requisito })
            typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, tenant);
        _plantillas.Agregar(plantilla);
        _lector.Documentos[0] = Documento(_documento, soloConclusion: false, deTrabajador: false);
        var comando = ComandoVeredicto() with { TipoDocumentoId = _tipoEmpresa.Id };
        (await RegistrarVeredicto().Handle(comando, default)).EsExitoso.Should().BeTrue();
        _veredictos.Lista.Single().CriterioOficial.Should().MatchRegex("^Rnt/2026-09/[A-F0-9]{64}$");
    }

    [Fact]
    public async Task Un_Documento_de_Empresa_toma_como_sujeto_la_Empresa_contratista_local_del_contrato()
    {
        var documento = Guid.NewGuid();
        _lector.Documentos.Add(Documento(documento, soloConclusion: false, deTrabajador: false));

        (await Registrar().Handle(Comando(_tipoEmpresa, documento: documento), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
        (evidencia.TrabajadorOrigenId, evidencia.SujetoNombre, evidencia.SujetoDocumentoIdentidad)
            .Should().Be(((Guid?)null, "Contratista de prueba", "B12345674"));
    }

    [Fact]
    public async Task Un_tipo_de_otro_ambito_que_el_sujeto_del_original_no_se_admite_y_no_copia_nada()
    {
        var deEmpresa = Guid.NewGuid();
        _lector.Documentos.Add(Documento(deEmpresa, soloConclusion: false, deTrabajador: false));

        var trabajadorConTipoDeEmpresa = await Registrar().Handle(Comando(_tipoEmpresa), CancellationToken.None);
        var empresaConTipoDeTrabajador = await Registrar().Handle(Comando(_tipoFormacion, documento: deEmpresa), CancellationToken.None);
        var rechazo = new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee.");
        var rechazoConTipoDeEmpresa = await Registrar().Handle(Comando(_tipoEmpresa) with { Rechazo = rechazo }, CancellationToken.None);

        trabajadorConTipoDeEmpresa.Error.Should().Be(EvidenciaInboundErrores.TipoNoEncontrado);
        empresaConTipoDeTrabajador.Error.Should().Be(EvidenciaInboundErrores.TipoNoEncontrado);
        rechazoConTipoDeEmpresa.Error.Should().Be(EvidenciaInboundErrores.TipoNoEncontrado,
            "un rechazo también deja evidencia bajo su tipo");
        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().NotContain("Archivo");
        _almacen.Guardados.Should().BeEmpty();
    }

    public static TheoryData<DateOnly, DateOnly?> FechasDistintasDelOriginal() => new()
    {
        { new DateOnly(2026, 3, 2), new DateOnly(2027, 3, 1) },
        { new DateOnly(2026, 3, 1), new DateOnly(2027, 6, 1) },
        { new DateOnly(2026, 3, 1), null },
    };

    [Theory]
    [MemberData(nameof(FechasDistintasDelOriginal))]
    public async Task Si_las_fechas_del_original_no_son_las_vistas_el_veredicto_es_un_conflicto_sin_copiar_nada(
        DateOnly emisionVista, DateOnly? vencimientoVisto)
    {
        var vistas = new FechasDocumentoVistas(emisionVista, vencimientoVisto);

        var validar = await Registrar().Handle(Comando() with { FechasVistas = vistas }, CancellationToken.None);
        var rechazar = await Registrar().Handle(ComandoRechazo() with { FechasVistas = vistas }, CancellationToken.None);

        validar.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        rechazar.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto,
            "el rechazo también guarda las fechas del original en su evidencia");
        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().NotContain("Archivo");
        _almacen.Guardados.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData(null)]
    public async Task Un_rol_que_no_valida_responde_no_encontrado_sin_llamar_al_lector(string? rol)
    {
        var resultado = await Registrar(rol).Handle(Comando(), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        _orden.Should().BeEmpty("sin autoridad no se llama a la base ni se abre nada");
    }

    [Fact]
    public async Task Un_contrato_fuera_de_cartera_responde_no_encontrado_sin_llamar_al_lector()
    {
        var resultado = await Registrar(clienteVisible: Guid.NewGuid()).Handle(Comando(), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        _orden.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_autorizacion_vigente_o_con_un_Documento_fuera_de_ella_responde_no_encontrado()
    {
        _lector.Autorizacion = _lector.Autorizacion! with { VigenteHoy = false, Revocada = true };
        (await Registrar().Handle(Comando(), CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);

        _lector.Autorizacion = _lector.Autorizacion with { VigenteHoy = true, Revocada = false };
        (await Registrar().Handle(Comando(documento: Guid.NewGuid()), CancellationToken.None))
            .Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);

        _repositorio.Agregadas.Should().BeEmpty();
        _originales.Aperturas.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_referencia_que_no_es_de_la_carpeta_del_Tenant_del_contrato_no_se_abre()
    {
        _lector.Referencia = $"{Guid.NewGuid():N}/original.pdf";

        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.OriginalSinArchivo);
        _originales.Aperturas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_guardado_falla_la_copia_se_elimina_y_no_queda_un_binario_huerfano()
    {
        _unidad.ExcepcionAlGuardar = new InvalidOperationException("fallo de guardado");

        var registrar = () => Registrar().Handle(Comando(), CancellationToken.None);

        await registrar.Should().ThrowAsync<InvalidOperationException>().WithMessage("fallo de guardado");
        _almacen.Guardados.Should().ContainSingle();
        _almacen.Eliminados.Should().Equal(_almacen.Guardados[0].Referencia);
    }

    [Fact]
    public async Task Un_rollback_despues_del_guardado_elimina_la_copia()
    {
        var fallo = new InvalidOperationException("fallo antes de confirmar");
        _serializacionFechas.FalloAntesDeConfirmar = fallo;

        var registrar = () => Registrar().Handle(Comando(), CancellationToken.None);

        (await registrar.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(fallo);
        _orden.Last().Should().Be("SaveChanges");
        _almacen.Guardados.Should().ContainSingle();
        _almacen.Eliminados.Should().Equal(_almacen.Guardados[0].Referencia);
    }

    [Fact]
    public async Task Una_confirmacion_indeterminada_conserva_la_copia_y_propaga_el_fallo()
    {
        var fallo = new InvalidOperationException("fallo durante la confirmación");
        _serializacionFechas.FalloConConfirmacionPosible = fallo;

        var registrar = () => Registrar().Handle(Comando(), CancellationToken.None);

        (await registrar.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(fallo);
        _orden.Last().Should().Be("SaveChanges");
        _almacen.Guardados.Should().ContainSingle();
        _almacen.Eliminados.Should().BeEmpty();
        _registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning)
            .Which.Excepcion.Should().BeSameAs(fallo);
    }

    [Fact]
    public async Task Si_tambien_falla_el_borrado_de_la_copia_se_registra_y_se_propaga_el_error_original()
    {
        _unidad.ExcepcionAlGuardar = new InvalidOperationException("fallo de guardado");
        var errorAlEliminar = new IOException("fallo al borrar");
        _almacen.ExcepcionAlEliminar = errorAlEliminar;

        var registrar = () => Registrar().Handle(Comando(), CancellationToken.None);

        await registrar.Should().ThrowAsync<InvalidOperationException>().WithMessage("fallo de guardado",
            "el error del borrado no tapa el que explica el fallo");
        _almacen.Eliminados.Should().ContainSingle();
        _registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error)
            .Which.Excepcion.Should().BeSameAs(errorAlEliminar, "la copia huérfana queda registrada");
    }

    [Fact]
    public async Task Una_apertura_marcada_cuando_el_listado_no_lo_estaba_aborta_sin_copiar()
    {
        // El listado dijo «sin marca» y la apertura, leída en otra sentencia, viene marcada: el Tenant propietario marcó su
        // tipo entre las dos lecturas. Sin conclusión transcrita, el certificado no se copia.
        _lector.SoloConclusionEnLaApertura = true;

        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada, "error genérico: no dice qué cambió en el otro Tenant");
        _originales.Aperturas.Should().BeEmpty("no se lee el binario");
        _almacen.Guardados.Should().BeEmpty("ni se copia");
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Documento_ya_registrado_en_el_contrato_responde_ya_registrada_sin_leer_ni_copiar()
    {
        (await Registrar().Handle(Comando(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _orden.Clear();

        var otra = await Registrar().Handle(Comando(), CancellationToken.None);

        otra.Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
        _orden.Should().BeEmpty("ni lectura del otro Tenant, ni apertura, ni copia, ni guardado");
        _almacen.Guardados.Should().ContainSingle("solo la copia de la primera");
        _repositorio.Agregadas.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_Documento_de_Empresa_con_un_tipo_de_solo_conclusion_no_se_admite_y_no_es_falta_de_identidad()
    {
        var documento = Guid.NewGuid();
        _lector.Documentos.Add(Documento(documento, soloConclusion: false, deTrabajador: false));

        var resultado = await Registrar().Handle(Comando(_tipoAptitud, ConclusionAptitud.Apto, documento), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.SoloConclusionNoAdmitida);
        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().NotContain("Archivo");
    }

    [Theory]
    [InlineData("12345678Z")]
    [InlineData("X1234567L")]
    [InlineData("PAB123456")]
    [InlineData("AB 123-45")]
    public async Task La_conclusion_admite_cualquier_documento_de_identidad_no_vacio_sin_validar_su_formato(string documentoIdentidad)
    {
        var documento = Guid.NewGuid();
        _lector.Documentos.Add(Documento(documento, soloConclusion: true, dni: documentoIdentidad));

        var resultado = await Registrar().Handle(Comando(_tipoAptitud, ConclusionAptitud.Apto, documento), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(documentoIdentidad);
        _repositorio.Agregadas.Should().ContainSingle().Which.SujetoDocumentoIdentidad.Should().Be(documentoIdentidad);
    }

    [Fact]
    public void Sin_documento_de_identidad_el_mensaje_dice_que_lo_corrige_la_Empresa_contratista_en_la_ficha_del_Trabajador()
    {
        EvidenciaInboundErrores.SinDocumentoIdentidad.Mensaje.Should()
            .Contain("Empresa contratista").And.Contain("ficha del Trabajador");
    }

    [Fact]
    public async Task Una_apertura_con_un_Tenant_propietario_que_no_es_el_del_contrato_no_se_abre()
    {
        var otroTenant = Guid.NewGuid();
        _lector.TenantPropietario = otroTenant;
        _lector.Referencia = $"{otroTenant:N}/original.pdf";
        _originales.Archivos[(otroTenant, _lector.Referencia)] = Contenido;

        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.OriginalSinArchivo);
        _originales.Aperturas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Fact]
    public async Task Rechazar_y_validar_aplican_la_misma_autoridad_y_solo_las_transiciones_existentes()
    {
        await Registrar().Handle(Comando(), CancellationToken.None);
        var evidencia = _repositorio.Agregadas.Single();
        var reloj = new RelojFijo(new DateTimeOffset(2026, 10, 24, 9, 0, 0, TimeSpan.Zero));

        RechazarEvidenciaInboundCommandHandler Rechazar(string rol, Guid cliente) =>
            new(_repositorio, _contratos, Alcance(cliente), new UsuarioConRol(rol), _unidad, reloj, new AutorizacionInboundQuePermite());
        ValidarEvidenciaInboundCommandHandler Validar(string rol, Guid cliente) =>
            new(_repositorio, _contratos, Alcance(cliente), new UsuarioConRol(rol), _unidad, reloj, new AutorizacionInboundQuePermite(),
                _serializacionFechas, new ActorFijo(SinImpersonacion));
        var rechazo = new RechazarEvidenciaInboundCommand(evidencia.Id, CausaRechazoEvidenciaInbound.DatosErroneos, "El NIE no coincide", evidencia.Version);

        (await Rechazar("Consulta", _cliente).Handle(rechazo, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        (await Rechazar("GestorCae", Guid.NewGuid()).Handle(rechazo, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        (await Validar("GestorCae", _cliente).Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.EstadoNoAdmite);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        _repositorio.EventosDeVeredicto.Should().BeEmpty();

        (await Rechazar("GestorCae", _cliente).Handle(rechazo, CancellationToken.None)).EsExitoso.Should().BeTrue();
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        (await Rechazar("GestorCae", _cliente).Handle(rechazo, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.EstadoNoAdmite);

        (await Validar("GestorCae", _cliente).Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        _repositorio.EventosDeVeredicto.Should().Equal(
            (evidencia.ContratoAccesoId, evidencia.Id, EstadoEvidenciaInbound.Rechazada),
            (evidencia.ContratoAccesoId, evidencia.Id, EstadoEvidenciaInbound.Aceptada));
        _lector.Llamadas.Should().Equal(["Autorizacion", "Documentos", "Archivo", "Documentos", "Documentos"],
            "el rechazo de una evidencia existente no lee el otro Tenant, y volver a validar lista sus Documentos sin abrir el archivo");
    }

    // --- D-12: nadie valida lo que subió ---

    [Fact]
    public async Task Validar_lo_que_subio_quien_valida_responde_ValidaLoQueSubio_sin_abrir_copiar_ni_guardar()
    {
        MarcarSubidoPorQuienLee();

        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.ValidaLoQueSubio);
        _orden.Should().Equal(["Autorizacion", "Documentos"], "se decide con el listado, antes de abrir el archivo y sin guardar");
        _originales.Aperturas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Rechazar_lo_que_subio_quien_valida_se_permite()
    {
        MarcarSubidoPorQuienLee();

        var resultado = await Registrar().Handle(ComandoRechazo(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("D-12 solo habla de Validar");
        _repositorio.Agregadas.Should().ContainSingle().Which.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
    }

    [Fact]
    public async Task Validar_lo_que_no_subio_quien_valida_se_permite()
    {
        _lector.Documentos[0].SubidoPorQuienLee.Should().BeFalse("control: el original no lleva la marca");

        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _repositorio.Agregadas.Should().ContainSingle().Which.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
    }

    /// <summary>
    /// La matriz de D-12.2 en esta capa: la comparación de autores la hace la función de la base (y la prueba
    /// LecturaInboundBajoRuntimeTests); aquí llega como marca, y la impersonación la cierra el handler.
    /// </summary>
    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, "EvidenciaInbound.ValidaLoQueSubio")]
    [InlineData(false, true, "EvidenciaInbound.ValidarBajoImpersonacionNoDisponible")]
    [InlineData(true, true, "EvidenciaInbound.ValidarBajoImpersonacionNoDisponible")]
    public async Task Validar_aplica_la_marca_y_bajo_impersonacion_falla_cerrado(bool marca, bool impersonacion, string? error)
    {
        if (marca) MarcarSubidoPorQuienLee();

        var resultado = await Registrar(actor: impersonacion ? ConImpersonacion : SinImpersonacion).Handle(Comando(), CancellationToken.None);

        if (error is null) resultado.EsExitoso.Should().BeTrue();
        else resultado.Error.Codigo.Should().Be(error);
        if (impersonacion)
            _lector.Llamadas.Should().BeEmpty("bajo impersonación no se lee el otro Tenant para luego no validar");
    }

    [Fact]
    public async Task Rechazar_bajo_impersonacion_se_permite()
    {
        var resultado = await Registrar(actor: ConImpersonacion).Handle(ComandoRechazo(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("la guarda provisional de D-12.2 solo cierra Validar");
    }

    private async Task<EvidenciaInbound> RechazadaAsync()
    {
        (await Registrar().Handle(ComandoRechazo(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _orden.Clear();
        _lector.Llamadas.Clear();
        return _repositorio.Agregadas.Single();
    }

    [Fact]
    public async Task Volver_a_validar_lo_que_subio_quien_valida_responde_ValidaLoQueSubio_sin_guardar()
    {
        var evidencia = await RechazadaAsync();
        MarcarSubidoPorQuienLee();

        var resultado = await Revalidar().Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.ValidaLoQueSubio);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        _orden.Should().Equal(["Documentos"], "solo lista, no abre el archivo ni guarda");
    }

    [Fact]
    public async Task Volver_a_validar_con_el_original_ya_no_visible_falla_cerrado()
    {
        var evidencia = await RechazadaAsync();
        _lector.Documentos.Clear();

        var resultado = await Revalidar().Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.OriginalNoVisibleParaRevalidar,
            "sin el original (sustituido, revocado o fuera de la autorización) no se sabe quién lo subió");
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        _orden.Should().NotContain("SaveChanges");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_Centro_dado_de_baja_no_se_vuelve_a_validar(bool mientrasEsperaElDocumento)
    {
        var evidencia = await RechazadaAsync();
        if (mientrasEsperaElDocumento)
            _serializacionFechas.AntesDeBloquear = () => _contratos.CentrosDeBaja.Add(_contrato.CentroId);
        else
            _contratos.CentrosDeBaja.Add(_contrato.CentroId);

        var resultado = await Revalidar().Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        _repositorio.EventosDeVeredicto.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
        if (!mientrasEsperaElDocumento)
            _lector.Llamadas.Should().BeEmpty("se responde antes de leer el otro Tenant");
    }

    [Fact]
    public async Task Volver_a_validar_bajo_impersonacion_falla_cerrado_sin_leer_el_otro_Tenant()
    {
        var evidencia = await RechazadaAsync();

        var resultado = await Revalidar(ConImpersonacion).Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        _lector.Llamadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Revalidar_exige_el_numero_visto_incluso_si_la_version_y_las_fechas_coinciden(
        bool porIdentidad, bool duranteLaEspera)
    {
        if (porIdentidad)
        {
            (await Registrar().Handle(Comando(), default)).EsExitoso.Should().BeTrue();
            _repositorio.Pendiente = _repositorio.Agregadas.Single().Id;
        }
        else
            await RechazadaAsync();

        var evidencia = _repositorio.Agregadas.Single();
        var anterior = (evidencia.Estado, evidencia.Version, evidencia.ValidadaEnUtc);
        var orden = new ValidarEvidenciaInboundCommand(evidencia.Id, FechasDelOriginal, evidencia.Version)
        { PorCambioDeIdentidad = porIdentidad };
        _orden.Clear();
        (await Revalidar().Handle(orden, default)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);

        void Cambiar() => _lector.Documentos[0] = _lector.Documentos[0] with { TrabajadorDni = "X1234567L" };
        if (duranteLaEspera) _serializacionFechas.AntesDeBloquear = Cambiar;
        else Cambiar();
        var resultado = await Revalidar().Handle(orden with { IdentidadVista = new("12345678Z") }, default);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (evidencia.Estado, evidencia.Version, evidencia.ValidadaEnUtc).Should().Be(anterior);
        _repositorio.EventosDeVeredicto.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
        (await Revalidar().Handle(orden with { IdentidadVista = new("x-123.4567 l") }, default)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Volver_a_validar_lo_que_no_subio_quien_valida_se_permite()
    {
        var evidencia = await RechazadaAsync();

        (await Revalidar().Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None)).EsExitoso.Should().BeTrue();

        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        evidencia.SubidoEnUtc.Should().Be(_lector.Documentos.Single().SubidoUtc);
        _orden.Should().Equal(["Documentos", "SaveChanges"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revalidar_exige_las_fechas_tanto_del_original_como_de_la_evidencia(bool seVieronLasDelOriginalActual)
    {
        var evidencia = await RechazadaAsync();
        var corregidas = FechasDelOriginal with { Vencimiento = null };
        _lector.Documentos[0] = _lector.Documentos[0] with { FechaVencimiento = corregidas.Vencimiento };
        var vistas = seVieronLasDelOriginalActual ? corregidas : FechasDelOriginal;

        var resultado = await Revalidar().Handle(new(evidencia.Id, vistas, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        _repositorio.EventosDeVeredicto.Should().BeEmpty();
        _orden.Should().Equal("Documentos");
    }

    [Fact]
    public async Task El_registro_directo_no_admite_Incompleto_ni_siquiera_sin_pipeline()
    {
        var comando = Comando() with
        {
            Rechazo = new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Incompleto, "Falta una página.")
        };
        var validacion = new RegistrarEvidenciaInboundCommandValidator().Validate(comando);
        validacion.Errors.Should().ContainSingle().Which.PropertyName.Should().Be("Rechazo.Causa");

        Func<Task> ejecutar = () => Registrar().Handle(comando, CancellationToken.None);
        var fallo = await ejecutar.Should().ThrowAsync<ValidationException>();
        fallo.Which.Errors.Should().BeEquivalentTo(validacion.Errors);
        _orden.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_rechazo_posterior_no_admite_Incompleto_ni_siquiera_sin_pipeline()
    {
        await Registrar().Handle(Comando(), CancellationToken.None);
        var evidencia = _repositorio.Agregadas.Single();
        var comando = new RechazarEvidenciaInboundCommand(evidencia.Id, CausaRechazoEvidenciaInbound.Incompleto,
            "Falta una página.", evidencia.Version);
        var validacion = new RechazarEvidenciaInboundCommandValidator().Validate(comando);
        validacion.Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(comando.Causa));
        var rechazar = new RechazarEvidenciaInboundCommandHandler(_repositorio, _contratos, Alcance(_cliente), new UsuarioConRol("GestorCae"),
            _unidad, new RelojFijo(Ahora), new AutorizacionInboundQuePermite());

        Func<Task> ejecutar = () => rechazar.Handle(comando, CancellationToken.None);
        var fallo = await ejecutar.Should().ThrowAsync<ValidationException>();
        fallo.Which.Errors.Should().BeEquivalentTo(validacion.Errors);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        _repositorio.EventosDeVeredicto.Should().BeEmpty();
    }

    [Fact]
    public async Task Registrar_sin_fechas_vistas_da_el_error_de_validacion_sin_leer_el_original()
    {
        var comando = Comando() with { FechasVistas = null! };
        var validacion = new RegistrarEvidenciaInboundCommandValidator().Validate(comando);
        validacion.Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(comando.FechasVistas));

        Func<Task> ejecutar = () => Registrar().Handle(comando, CancellationToken.None);
        var fallo = await ejecutar.Should().ThrowAsync<ValidationException>();
        fallo.Which.Errors.Should().BeEquivalentTo(validacion.Errors);
        _orden.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revalidar_por_identidad_exige_la_misma_solicitud_bajo_el_cerrojo(bool conservar)
    {
        await Registrar().Handle(Comando(), default);
        var evidencia = _repositorio.Agregadas.Single();
        var orden = new ValidarEvidenciaInboundCommand(evidencia.Id, FechasDelOriginal, evidencia.Version)
        { PorCambioDeIdentidad = true, IdentidadVista = new("12345678Z") };
        (await Revalidar().Handle(orden, default)).Error.Should().Be(EvidenciaInboundErrores.EstadoNoAdmite);
        _repositorio.Pendiente = evidencia.Id;
        _serializacionFechas.AntesDeBloquear = () => _repositorio.Pendiente = conservar ? evidencia.Id : null;
        var fecha = evidencia.ValidadaEnUtc;
        var resultado = await Revalidar().Handle(orden, default);
        resultado.EsExitoso.Should().Be(conservar);
        (evidencia.ValidadaEnUtc > fecha).Should().Be(conservar);
        _repositorio.EventosDeVeredicto.Count.Should().Be(conservar ? 1 : 0);
    }

    // La transacción de comando vacía el seguimiento si reintenta: la evidencia que se valida se relee dentro de la
    // serialización y se vuelve a comprobar, no se usa la leída antes de entrar.
    [Fact]
    public async Task Revalidar_relee_la_evidencia_bajo_el_cerrojo_y_no_valida_la_que_ya_no_se_ve()
    {
        var evidencia = await RechazadaAsync();
        _serializacionFechas.AntesDeBloquear = () => _repositorio.Agregadas.Clear();

        var resultado = await Revalidar().Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        _repositorio.EventosDeVeredicto.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
    }

    [Fact]
    public async Task Revalidar_relee_la_evidencia_bajo_el_cerrojo_y_no_valida_la_que_ya_no_esta_rechazada()
    {
        var evidencia = await RechazadaAsync();
        _serializacionFechas.AntesDeBloquear = () => evidencia.Validar(Guid.NewGuid(), new DateTime(2026, 10, 24, 8, 0, 0, DateTimeKind.Utc));

        var resultado = await Revalidar().Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.EstadoNoAdmite);
        _repositorio.EventosDeVeredicto.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
    }

    // E07: dos cambios mientras se espera el cerrojo (validar y volver a rechazar) dejan el mismo estado y las mismas
    // fechas; solo la versión distingue la evidencia que se vio de la que hay ahora.
    [Fact]
    public async Task Revalidar_relee_la_evidencia_bajo_el_cerrojo_y_no_valida_si_cambio_la_version_aunque_vuelva_a_estar_rechazada()
    {
        var evidencia = await RechazadaAsync();
        var comando = new ValidarEvidenciaInboundCommand(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") };
        _serializacionFechas.AntesDeBloquear = () =>
        {
            evidencia.Validar(Guid.NewGuid(), new DateTime(2026, 10, 24, 8, 0, 0, DateTimeKind.Utc));
            evidencia.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Otra vez", Guid.NewGuid(), new DateTime(2026, 10, 24, 8, 30, 0, DateTimeKind.Utc));
            // El interceptor de concurrencia renueva la versión en cada guardado; el repositorio falso no guarda.
            typeof(EntidadBase).GetProperty(nameof(EntidadBase.Version))!.SetValue(evidencia, Guid.NewGuid());
        };

        var resultado = await Revalidar().Handle(comando, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        _repositorio.EventosDeVeredicto.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
    }

    [Fact]
    public async Task Revalidar_con_una_version_que_no_es_la_actual_da_conflicto_sin_leer_el_otro_Tenant()
    {
        var evidencia = await RechazadaAsync();

        var resultado = await Revalidar().Handle(new(evidencia.Id, FechasDelOriginal, Guid.NewGuid()) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        _lector.Llamadas.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ConclusionAptitud.Apto)]
    [InlineData(ConclusionAptitud.NoApto)]
    public async Task Un_certificado_de_aptitud_rechazado_no_se_vuelve_a_validar_ni_se_lee_su_original(ConclusionAptitud? conclusion)
    {
        var evidencia = await RechazadaAsync();
        typeof(EvidenciaInbound).GetProperty(nameof(EvidenciaInbound.SoloConclusionAptitud))!.SetValue(evidencia, true);
        typeof(EvidenciaInbound).GetProperty(nameof(EvidenciaInbound.ConclusionAptitud))!.SetValue(evidencia, conclusion);

        var resultado = await Revalidar().Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.EstadoNoAdmite);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        _lector.Llamadas.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rechazar_exige_la_version_vista(bool versionVacia)
    {
        await Registrar().Handle(Comando(), CancellationToken.None);
        var evidencia = _repositorio.Agregadas.Single();
        _orden.Clear();
        var rechazar = new RechazarEvidenciaInboundCommandHandler(_repositorio, _contratos, Alcance(_cliente), new UsuarioConRol("GestorCae"),
            _unidad, new RelojFijo(new DateTimeOffset(2026, 10, 24, 9, 0, 0, TimeSpan.Zero)), new AutorizacionInboundQuePermite());
        var versionVista = versionVacia ? Guid.Empty : Guid.NewGuid();

        var resultado = await rechazar.Handle(
            new(evidencia.Id, CausaRechazoEvidenciaInbound.DatosErroneos, "El NIE no coincide", versionVista), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        _repositorio.EventosDeVeredicto.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
    }

    [Fact]
    public async Task Revalidar_sin_fechas_vistas_da_el_error_de_validacion_sin_leer_el_original()
    {
        var evidencia = await RechazadaAsync();
        var comando = new ValidarEvidenciaInboundCommand(evidencia.Id, null!, evidencia.Version) { IdentidadVista = new("12345678Z") };
        var validacion = new ValidarEvidenciaInboundCommandValidator().Validate(comando);
        validacion.Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(comando.FechasVistas));

        Func<Task> ejecutar = () => Revalidar().Handle(comando, CancellationToken.None);
        var fallo = await ejecutar.Should().ThrowAsync<ValidationException>();
        fallo.Which.Errors.Should().BeEquivalentTo(validacion.Errors);
        _orden.Should().BeEmpty();
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Si_el_original_cambia_entre_el_listado_y_el_bloqueo_no_se_guarda_el_veredicto(
        bool soloConclusion, bool rechazoInicial)
    {
        _lector.Documentos[0] = _lector.Documentos[0] with { SoloConclusionAptitud = soloConclusion };
        _serializacionFechas.AntesDeBloquear = () =>
            _lector.Documentos[0] = _lector.Documentos[0] with { FechaVencimiento = null };
        var comando = soloConclusion ? Comando(_tipoAptitud, ConclusionAptitud.Apto)
            : rechazoInicial ? ComandoRechazo() : Comando();

        var resultado = await Registrar().Handle(comando, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _orden.Should().NotContain("SaveChanges");
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Eliminados.Should().Equal(_almacen.Guardados.Select(g => g.Referencia));
        _almacen.Guardados.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_las_fechas_cambian_durante_la_copia_el_veredicto_no_usa_las_nuevas()
    {
        var corregido = _lector.Documentos[0] with { FechaVencimiento = FechasDelOriginal.Vencimiento!.Value.AddDays(1) };
        _almacen.DespuesDeCopiar = () => _lector.Documentos[0] = corregido;

        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _repositorio.Agregadas.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
        _almacen.Eliminados.Should().Equal(_almacen.Guardados.Should().ContainSingle().Which.Referencia);
    }

    [Fact]
    public async Task Si_el_binario_cambia_durante_la_copia_el_veredicto_descarta_la_copia_anterior()
    {
        _almacen.DespuesDeCopiar = () => _lector.Referencia = $"{_tenantContratista:N}/firmado.pdf";

        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _originales.Aperturas.Should().Equal([(_tenantContratista, _referenciaOriginal)]);
        _repositorio.Agregadas.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
        _almacen.Eliminados.Should().Equal(_almacen.Guardados.Should().ContainSingle().Which.Referencia);
    }

    [Fact]
    public async Task Revalidar_aborta_si_cambia_la_emision_del_original_aunque_la_evidencia_conserve_las_fechas_vistas()
    {
        var evidencia = await RechazadaAsync();
        _serializacionFechas.AntesDeBloquear = () =>
            _lector.Documentos[0] = _lector.Documentos[0] with { FechaEmision = FechasDelOriginal.Emision.AddDays(1) };

        var resultado = await Revalidar().Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        _repositorio.EventosDeVeredicto.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
    }

    [Fact]
    public async Task Las_consultas_responden_no_encontrado_sin_autoridad_y_no_exponen_la_referencia_del_archivo()
    {
        await Registrar().Handle(Comando(), CancellationToken.None);
        var evidencia = _repositorio.Agregadas.Single();
        var contexto = new EvidenciasQueryContextFalso(_repositorio.Agregadas);

        ObtenerEvidenciasInboundQueryHandler Lista(string rol, Guid cliente) =>
            new(contexto, _tipos, _contratos, Alcance(cliente), new UsuarioConRol(rol), new AutorizacionInboundQuePermite());
        ObtenerEvidenciaInboundPorIdQueryHandler PorId(string rol, Guid cliente) =>
            new(contexto, _tipos, _contratos, Alcance(cliente), new UsuarioConRol(rol), new AutorizacionInboundQuePermite());

        (await Lista("Consulta", _cliente).Handle(new(_contrato.Id), CancellationToken.None)).Should().BeNull();
        (await Lista("GestorCae", Guid.NewGuid()).Handle(new(_contrato.Id), CancellationToken.None)).Should().BeNull();
        (await PorId("GestorCae", Guid.NewGuid()).Handle(new(evidencia.Id), CancellationToken.None)).Should().BeNull();
        (await PorId("GestorCae", _cliente).Handle(new(Guid.NewGuid()), CancellationToken.None)).Should().BeNull();

        var lista = await Lista("GestorCae", _cliente).Handle(new(_contrato.Id), CancellationToken.None);
        var dto = lista.Should().ContainSingle().Subject;
        dto.Id.Should().Be(evidencia.Id);
        dto.Version.Should().Be(evidencia.Version);
        dto.TieneArchivo.Should().BeTrue();
        dto.TipoDocumentoNombre.Should().Be("Formación PRL");
        typeof(EvidenciaInboundDto).GetProperties().Select(p => p.Name).Should().NotContain("ArchivoUrl");
        var detalle = await PorId("GestorCae", _cliente).Handle(new(evidencia.Id), CancellationToken.None);
        detalle!.Id.Should().Be(evidencia.Id);
        detalle.Version.Should().Be(evidencia.Version);
    }

    private async Task<EvidenciaInbound> RegistrarCertificadoAsync()
    {
        _lector.Documentos[0] = _lector.Documentos[0] with { SoloConclusionAptitud = true };
        (await Registrar().Handle(Comando(_tipoAptitud, ConclusionAptitud.Apto), CancellationToken.None)).EsExitoso.Should().BeTrue();
        return _repositorio.Agregadas.Last();
    }

    private ObtenerCopiaCertificadoAptitudQueryHandler AbrirCopia(RegistroAccesoFalso acceso, AlmacenDeLectura almacen,
        string rol = "GestorCae", Guid? cliente = null) =>
        new(new EvidenciasQueryContextFalso(_repositorio.Agregadas), _contratos, Alcance(cliente ?? _cliente), new UsuarioConRol(rol),
            new AutorizacionInboundQuePermite(), almacen, acceso,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ObtenerCopiaCertificadoAptitudQueryHandler>.Instance);

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    public async Task La_copia_del_certificado_se_abre_registrando_la_evidencia(string rol)
    {
        var evidencia = await RegistrarCertificadoAsync();
        var acceso = new RegistroAccesoFalso();

        var copia = await AbrirCopia(acceso, new AlmacenDeLectura(evidencia.ArchivoUrl!), rol).Handle(new(evidencia.Id), CancellationToken.None);

        copia!.Contenido.Should().Equal(Contenido);
        copia.TipoMime.Should().Be("application/pdf");
        acceso.Registros.Should().Equal((evidencia.Id, CaeManager.Domain.Auditoria.TipoAccesoDocumentoSensible.Apertura));
    }

    [Fact]
    public async Task La_copia_del_certificado_no_se_abre_ni_se_registra_sin_autoridad_ni_para_otro_tipo()
    {
        var certificado = await RegistrarCertificadoAsync();
        var formacion = Guid.NewGuid();
        _lector.Documentos.Add(Documento(formacion, soloConclusion: false));
        (await Registrar().Handle(Comando(documento: formacion), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var deFormacion = _repositorio.Agregadas.Last();
        var acceso = new RegistroAccesoFalso();
        var almacen = new AlmacenDeLectura(certificado.ArchivoUrl!, deFormacion.ArchivoUrl!);

        (await AbrirCopia(acceso, almacen, rol: "Consulta").Handle(new(certificado.Id), CancellationToken.None)).Should().BeNull();
        (await AbrirCopia(acceso, almacen, rol: "Cliente").Handle(new(certificado.Id), CancellationToken.None)).Should().BeNull();
        (await AbrirCopia(acceso, almacen, cliente: Guid.NewGuid()).Handle(new(certificado.Id), CancellationToken.None)).Should().BeNull();
        (await AbrirCopia(acceso, almacen).Handle(new(deFormacion.Id), CancellationToken.None)).Should().BeNull("solo el certificado de aptitud");
        (await AbrirCopia(acceso, almacen).Handle(new(Guid.NewGuid()), CancellationToken.None)).Should().BeNull();

        almacen.Aperturas.Should().BeEmpty();
        acceso.Registros.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_el_archivo_o_sin_registro_la_copia_del_certificado_no_se_entrega()
    {
        var evidencia = await RegistrarCertificadoAsync();
        var acceso = new RegistroAccesoFalso();
        (await AbrirCopia(acceso, new AlmacenDeLectura()).Handle(new(evidencia.Id), CancellationToken.None)).Should().BeNull();
        (await AbrirCopia(acceso, new AlmacenDeLectura(evidencia.ArchivoUrl!) { Contenido = "%PDF otro"u8.ToArray() })
            .Handle(new(evidencia.Id), CancellationToken.None)).Should().BeNull("no es el archivo con el que se validó");
        acceso.Registros.Should().BeEmpty("no se entregó nada");

        acceso.Fallo = new CaeManager.Application.Auditoria.AccesoDocumentoSensibleNoRegistradoException(evidencia.Id);
        Func<Task> abrir = () => AbrirCopia(acceso, new AlmacenDeLectura(evidencia.ArchivoUrl!)).Handle(new(evidencia.Id), CancellationToken.None);
        await abrir.Should().ThrowAsync<CaeManager.Application.Auditoria.AccesoDocumentoSensibleNoRegistradoException>();
    }

    private sealed class RegistroAccesoFalso : IRegistroAccesoDocumentoSensibleService
    {
        public List<(Guid Recurso, CaeManager.Domain.Auditoria.TipoAccesoDocumentoSensible Acceso)> Registros { get; } = [];
        public Exception? Fallo { get; set; }

        public Task RegistrarSiSensibleAsync(Guid documentoId, CaeManager.Domain.Auditoria.TipoAccesoDocumentoSensible tipoAcceso,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Una evidencia no es un Documento.");

        public Task RegistrarSiSensibleAsync(Guid recursoId, Guid tipoDocumentoId,
            CaeManager.Domain.Auditoria.TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("El registro de un certificado no depende de cómo clasifique hoy su tipo el Tenant.");

        public Task RegistrarDatoDeSaludAsync(Guid recursoId, CaeManager.Domain.Auditoria.TipoAccesoDocumentoSensible tipoAcceso,
            CancellationToken cancellationToken = default)
        {
            if (Fallo is not null) throw Fallo;
            Registros.Add((recursoId, tipoAcceso));
            return Task.CompletedTask;
        }
    }

    private sealed class AlmacenDeLectura(params string[] referencias) : IFileStorageService
    {
        public List<string> Aperturas { get; } = [];
        public byte[] Contenido { get; init; } = EvidenciasInboundTests.Contenido;

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Aperturas.Add(identificador);
            return referencias.Contains(identificador)
                ? Task.FromResult<Stream>(new MemoryStream(Contenido)) : throw new FileNotFoundException();
        }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // A-2: la copia de una evidencia de Empresa lleva la razón social y el CIF de la Empresa contratista. Fuera del ámbito de
    // lectura de Empresas salen a null por contrato y por identificador; la fila y la evidencia del Trabajador no cambian.
    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen, false, false)]
    [InlineData(PapelActivo.TenantDeOrigen, true, true)]
    [InlineData(PapelActivo.Inbound, false, true)]
    public async Task Las_consultas_de_evidencias_solo_nombran_a_la_Empresa_contratista_dentro_del_ambito_de_Empresas(
        PapelActivo papel, bool empresaEnCartera, bool presentable)
    {
        var documentoEmpresa = Guid.NewGuid();
        _lector.Documentos.Add(Documento(documentoEmpresa, soloConclusion: false, deTrabajador: false));
        (await Registrar().Handle(Comando(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await Registrar().Handle(Comando(_tipoEmpresa, documento: documentoEmpresa), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var deEmpresa = _repositorio.Agregadas.Single(e => e.TrabajadorOrigenId is null);
        var contexto = new EvidenciasQueryContextFalso(_repositorio.Agregadas);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente],
            empresaIdsVisibles: empresaEnCartera ? _empresas.ListaEmpresas.Select(e => e.Id).ToList() : []);
        var usuario = new UsuarioLecturaInboundFalso(papel);

        var lista = await new ObtenerEvidenciasInboundQueryHandler(contexto, _tipos, _contratos, alcance, usuario, new AutorizacionInboundQuePermite())
            .Handle(new(_contrato.Id), CancellationToken.None);
        var detalle = await new ObtenerEvidenciaInboundPorIdQueryHandler(contexto, _tipos, _contratos, alcance, usuario, new AutorizacionInboundQuePermite())
            .Handle(new(deEmpresa.Id), CancellationToken.None);

        var nombre = presentable ? "Contratista de prueba" : null;
        var cif = presentable ? "B12345674" : null;
        lista.Should().HaveCount(2);
        lista!.Single(d => d.Id == deEmpresa.Id).Should().Match<EvidenciaInboundDto>(d => d.SujetoNombre == nombre && d.SujetoDocumentoIdentidad == cif);
        lista!.Single(d => d.TrabajadorOrigenId != null).Should().Match<EvidenciaInboundDto>(
            d => d.SujetoNombre == "Ana Pérez" && d.SujetoDocumentoIdentidad == "12345678Z");
        detalle.Should().NotBeNull();
        (detalle!.SujetoNombre, detalle.SujetoDocumentoIdentidad).Should().Be((nombre, cif));
    }

    // --- Demo mínima (DECISION_LOG 2026-11-17, opción b): Rechazar con rechazo inicial y la cola de validación ---

    private RegistrarEvidenciaInboundCommand ComandoRechazo(string motivo = "La fecha de emisión no se lee.", Guid? documento = null) =>
        Comando(documento: documento) with { Rechazo = new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, motivo) };

    [Fact]
    public async Task Rechazar_registra_la_evidencia_ya_rechazada_en_el_unico_guardado()
    {
        var resultado = await Registrar().Handle(ComandoRechazo(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
        (evidencia.Estado, evidencia.CausaRechazo, evidencia.MotivoRechazo)
            .Should().Be((EstadoEvidenciaInbound.Rechazada, CausaRechazoEvidenciaInbound.Ilegible, "La fecha de emisión no se lee."));
        evidencia.RechazadaPorUsuarioId.Should().NotBeNull();
        _orden.Where(o => o == "SaveChanges").Should().ContainSingle("nunca se guarda Aceptada para rechazarla después");
    }

    public static TheoryData<ConclusionAptitud?, bool, bool> CombinacionesDelRegistro()
    {
        var datos = new TheoryData<ConclusionAptitud?, bool, bool>();
        foreach (var conclusion in Enum.GetValues<ConclusionAptitud>().Cast<ConclusionAptitud?>().Prepend(null))
            foreach (var conRechazo in new[] { false, true })
                foreach (var conVeredicto in new[] { false, true })
                    datos.Add(conclusion, conRechazo, conVeredicto);
        return datos;
    }

    /// <summary>Todas las combinaciones, con y sin la validación del pipeline: la materialización llama al handler directamente.</summary>
    [Theory]
    [MemberData(nameof(CombinacionesDelRegistro))]
    public async Task La_conclusion_de_aptitud_no_se_combina_con_un_rechazo_ni_con_un_veredicto_previo(
        ConclusionAptitud? conclusion, bool conRechazo, bool conVeredicto)
    {
        var certificado = Guid.NewGuid();
        _lector.Documentos.Add(Documento(certificado, soloConclusion: true));
        var comando = Comando(_tipoAptitud, conclusion, certificado) with
        {
            Rechazo = conRechazo ? new(CausaRechazoEvidenciaInbound.DatosErroneos, "Los datos no coinciden.") : null,
            VeredictoId = conVeredicto ? Guid.NewGuid() : null
        };

        var validacion = new RegistrarEvidenciaInboundCommandValidator().Validate(comando);
        Func<Task<Result<Guid>>> registrar = () => Registrar().Handle(comando, CancellationToken.None);

        if (conclusion is not null && (conRechazo || conVeredicto))
        {
            validacion.Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(comando.Conclusion));
            (await registrar.Should().ThrowAsync<ValidationException>()).Which.Errors.Should().BeEquivalentTo(validacion.Errors);
            _orden.Should().BeEmpty("se decide antes de leer nada");
        }
        else
        {
            validacion.IsValid.Should().BeTrue();
            var resultado = await registrar();
            if (conclusion is not null)
            {
                resultado.EsExitoso.Should().BeTrue();
                var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
                (evidencia.Estado, evidencia.ConclusionAptitud).Should().Be((EstadoEvidenciaInbound.Aceptada, conclusion));
                return;
            }

            resultado.Error.Should().Be(conVeredicto ? VeredictoInboundErrores.NoAplicable : EvidenciaInboundErrores.FaltaConclusion);
        }

        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto)]
    [InlineData(ConclusionAptitud.AptoConRestricciones)]
    [InlineData(ConclusionAptitud.NoApto)]
    public async Task Un_certificado_de_aptitud_registrado_no_se_rechaza_ni_se_revalida_por_identidad(ConclusionAptitud conclusion)
    {
        var certificado = Guid.NewGuid();
        _lector.Documentos.Add(Documento(certificado, soloConclusion: true));
        (await Registrar().Handle(Comando(_tipoAptitud, conclusion, certificado), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var evidencia = _repositorio.Agregadas.Single();
        var version = evidencia.Version;
        _orden.Clear();
        RechazarEvidenciaInboundCommandHandler Rechazar(Guid cliente) => new(_repositorio, _contratos, Alcance(cliente),
            new UsuarioConRol("GestorCae"), _unidad, new RelojFijo(Ahora), new AutorizacionInboundQuePermite());
        var comando = new RechazarEvidenciaInboundCommand(evidencia.Id, CausaRechazoEvidenciaInbound.DatosErroneos,
            "Los datos no coinciden.", version);

        (await Rechazar(_cliente).Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.CertificadoNoSeRechaza);
        (await Rechazar(Guid.NewGuid()).Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada,
            "fuera de la cartera no se dice que es un certificado");

        _repositorio.Pendiente = evidencia.Id;
        var revision = new ValidarEvidenciaInboundCommand(evidencia.Id, FechasDelOriginal, version)
        { PorCambioDeIdentidad = true, IdentidadVista = new("12345678Z") };
        (await Revalidar().Handle(revision, default)).Error.Should().Be(EvidenciaInboundErrores.EstadoNoAdmite);

        (evidencia.Estado, evidencia.ConclusionAptitud, evidencia.Version).Should().Be((EstadoEvidenciaInbound.Aceptada, conclusion, version));
        _repositorio.EventosDeVeredicto.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
    }

    // --- Devolver un certificado de aptitud por sus fechas (Chris, 2026-12-26) ---

    private RegistrarEvidenciaInboundCommand ComandoDevolucion(
        MotivoDevolucionCertificado motivo = MotivoDevolucionCertificado.FechaVencimiento)
    {
        _lector.Documentos[0] = _lector.Documentos[0] with { SoloConclusionAptitud = true };
        return Comando(_tipoAptitud) with { HuellaVista = HuellaDelContenido, Devolucion = new(motivo, true) };
    }

    [Fact]
    public async Task Devolver_un_certificado_lo_registra_rechazado_sin_conclusion_ni_copia_y_lo_saca_de_la_cola()
    {
        var comando = ComandoDevolucion();
        (await EnCola()).Should().BeTrue("control: antes de decidir está en la cola");

        (await Registrar().Handle(comando, CancellationToken.None)).EsExitoso.Should().BeTrue();

        _repositorio.EstadosAlAgregar.Should().Equal(EstadoEvidenciaInbound.Rechazada);
        var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
        (evidencia.EsCertificadoDevuelto, evidencia.CausaRechazo, evidencia.MotivoRechazo, evidencia.ArchivoUrl, evidencia.HuellaSha256)
            .Should().Be((true, CausaRechazoEvidenciaInbound.DatosErroneos,
                "La fecha de vencimiento no coincide con la del certificado.", (string?)null, (string?)null));
        _almacen.Guardados.Should().BeEmpty("lo devuelto no se copia");
        (await EnCola()).Should().BeFalse();
    }

    [Fact]
    public async Task Devolver_un_certificado_exige_haber_visto_el_archivo_actual()
    {
        var comando = ComandoDevolucion();

        (await Registrar().Handle(comando with { HuellaVista = null }, CancellationToken.None))
            .Error.Should().Be(EvidenciaInboundErrores.OriginalNoExaminado);
        _originales.Archivos[(_tenantContratista, _referenciaOriginal)] = "%PDF firmado"u8.ToArray();
        (await Registrar().Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.OriginalNoExaminado);
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Devolver_un_certificado_con_las_fechas_ya_corregidas_no_registra_nada()
    {
        var comando = ComandoDevolucion();
        _serializacionFechas.AntesDeBloquear = () =>
            _lector.Documentos[0] = _lector.Documentos[0] with { FechaVencimiento = FechasDelOriginal.Vencimiento!.Value.AddDays(1) };

        (await Registrar().Handle(comando, CancellationToken.None)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_documento_que_no_es_certificado_de_aptitud_no_se_devuelve_asi()
    {
        var comando = Comando() with { HuellaVista = HuellaDelContenido, Devolucion = new(MotivoDevolucionCertificado.AmbasFechas, true) };

        (await Registrar().Handle(comando, CancellationToken.None))
            .Error.Should().Be(EvidenciaInboundErrores.DevolucionSoloDeCertificado);
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Devolver_un_certificado_admite_una_emision_futura()
    {
        // Una fecha de emisión futura es justo una fecha mal puesta: validar no la admite, devolver sí.
        var futura = new FechasDocumentoVistas(new DateOnly(2099, 1, 1), null);
        var comando = ComandoDevolucion(MotivoDevolucionCertificado.FechaEmision) with { FechasVistas = futura };
        _lector.Documentos[0] = _lector.Documentos[0] with { FechaEmision = futura.Emision, FechaVencimiento = null };
        (await Registrar().Handle(Comando(_tipoAptitud, ConclusionAptitud.Apto) with { FechasVistas = futura }, CancellationToken.None))
            .Error.Should().Be(EvidenciaInboundErrores.EmisionFutura, "control: validar sigue cerrado");

        (await Registrar().Handle(comando, CancellationToken.None)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task No_devuelve_un_certificado_quien_lo_subio_ni_quien_actua_en_nombre_de_otro()
    {
        var comando = ComandoDevolucion();

        (await Registrar(actor: ConImpersonacion).Handle(comando, CancellationToken.None))
            .Error.Should().Be(EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible);
        _lector.Llamadas.Should().BeEmpty();
        MarcarSubidoPorQuienLee();
        (await Registrar().Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.ValidaLoQueSubio);
        _repositorio.Agregadas.Should().BeEmpty();
        _originales.Aperturas.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_declarar_que_no_dice_No_apto_no_se_devuelve_ni_se_lee_nada()
    {
        var comando = ComandoDevolucion() with { Devolucion = new(MotivoDevolucionCertificado.AmbasFechas, false) };

        new RegistrarEvidenciaInboundCommandValidator().Validate(comando).Errors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be("Falta la declaración.");
        var registrar = () => Registrar().Handle(comando, CancellationToken.None);
        await registrar.Should().ThrowAsync<ValidationException>("la materialización llama al handler sin pasar por el validador");

        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().BeEmpty();
        _orden.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ConclusionAptitud.NoApto, false)]
    [InlineData(ConclusionAptitud.Apto, true)]
    public async Task Tras_el_corte_no_se_devuelve_un_original_que_ya_se_leyo_como_No_apto(ConclusionAptitud anterior, bool seDevuelve)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var corte = Ahora.UtcDateTime.AddMinutes(-5);
        Reincorporar(corte, TratamientoRequisitosReingreso.Rechazar);
        var comando = ComandoDevolucion();
        var original = _lector.Documentos[0] = _lector.Documentos[0] with { SubidoUtc = corte.AddSeconds(1) };
        var leida = EvidenciaInbound.Registrar(
            new(_contrato.Id, _tenantContratista, _documento, Guid.NewGuid()), _tipoAptitud.Id,
            new(original.TrabajadorId, "Ana Pérez", "12345678Z"), original.FechaEmision, original.FechaVencimiento,
            true, anterior, new("apto.pdf", HuellaDelContenido), _gestor, corte.AddMinutes(1));
        leida.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Datos incorrectos", _gestor, corte.AddMinutes(2));
        _repositorio.Agregadas.Add(leida);

        var resultado = await Registrar().Handle(comando, CancellationToken.None);

        resultado.EsExitoso.Should().Be(seDevuelve);
        if (!seDevuelve)
        {
            resultado.Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
            _originales.Aperturas.Should().BeEmpty("lo que ya no se puede devolver no deja una apertura en el otro Tenant");
        }
        _repositorio.Agregadas.Should().HaveCount(seDevuelve ? 2 : 1);
    }

    [Fact]
    public async Task No_se_devuelve_si_otro_contrato_lee_No_apto_en_ese_original_mientras_se_decide()
    {
        var comando = ComandoDevolucion();
        _serializacionFechas.AntesDeBloquear = () => _repositorio.Agregadas.Add(EvidenciaInbound.Registrar(
            new(Guid.NewGuid(), _tenantContratista, _documento, Guid.NewGuid()), _tipoAptitud.Id,
            new(_lector.Documentos[0].TrabajadorId, "Ana Pérez", "12345678Z"), FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento,
            true, ConclusionAptitud.NoApto, new("apto.pdf", HuellaDelContenido), _gestor, Ahora.UtcDateTime));

        (await Registrar().Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);

        _repositorio.Agregadas.Should().ContainSingle().Which.ConclusionAptitud.Should().Be(ConclusionAptitud.NoApto);
    }

    [Theory]
    [InlineData("Consulta", true)]
    [InlineData("GestorCae", false)]
    public async Task Devolver_un_certificado_pide_el_rol_y_la_cartera_de_validar(string rol, bool enCartera)
    {
        var comando = ComandoDevolucion();

        var resultado = await Registrar(rol, enCartera ? null : Guid.NewGuid()).Handle(comando, CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().BeEmpty("sin permiso no se lee nada del otro Tenant");
    }

    [Fact]
    public async Task Un_certificado_devuelto_no_se_vuelve_a_validar()
    {
        (await Registrar().Handle(ComandoDevolucion(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var evidencia = _repositorio.Agregadas.Single();

        var resultado = await Revalidar().Handle(new(evidencia.Id, FechasDelOriginal, evidencia.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
    }

    [Fact]
    public void Una_devolucion_solo_lleva_un_motivo_de_la_lista()
    {
        var validador = new RegistrarEvidenciaInboundCommandValidator();
        var comando = ComandoDevolucion();
        validador.Validate(comando).IsValid.Should().BeTrue();

        foreach (var mala in new[]
                 {
                     comando with { Conclusion = ConclusionAptitud.NoApto },
                     comando with { Rechazo = new(CausaRechazoEvidenciaInbound.Otro, "Texto libre.") },
                     comando with { VeredictoId = Guid.NewGuid() },
                     comando with { Devolucion = new((MotivoDevolucionCertificado)99, true) },
                 })
            validador.Validate(mala).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Un_Rechazar_no_deja_rastro_de_Validado_en_auditoria_ni_en_eventos()
    {
        // La auditoría de la entidad la escribe AuditoriaInterceptor al guardar: una fila «Creado» con los valores que la
        // entrada Added tiene en ese instante. Ni la entidad ni el handler emiten eventos ni avisos: nada se publica antes
        // del guardado con el estado intermedio.
        var estadosAlGuardar = new List<EstadoEvidenciaInbound>();
        _unidad.AlGuardar = () => estadosAlGuardar.AddRange(_repositorio.Agregadas.Select(e => e.Estado));

        (await Registrar().Handle(ComandoRechazo(), CancellationToken.None)).EsExitoso.Should().BeTrue();

        _repositorio.EstadosAlAgregar.Should().Equal([EstadoEvidenciaInbound.Rechazada], "llega al seguimiento de cambios ya rechazada");
        estadosAlGuardar.Should().Equal([EstadoEvidenciaInbound.Rechazada], "la única fila de auditoría lleva el estado Rechazada");
        typeof(RegistrarEvidenciaInboundCommandHandler).GetConstructors().SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType)
            .Should().NotContain(t => typeof(IPublisher).IsAssignableFrom(t), "el handler no publica eventos ni avisos");
        typeof(EvidenciaInbound).GetProperties().Select(p => p.PropertyType.Name)
            .Should().NotContain(n => n.Contains("Evento") || n.Contains("Event"), "la entidad no acumula eventos de dominio");
    }

    [Theory]
    [InlineData("GestorCae", false)]
    [InlineData("Consulta", true)]
    public async Task Rechazar_fuera_de_cartera_o_sin_rol_que_valida_responde_no_encontrado_sin_leer_el_otro_Tenant(string rol, bool clienteDeLaCartera)
    {
        var resultado = await Registrar(rol, clienteDeLaCartera ? _cliente : Guid.NewGuid()).Handle(ComandoRechazo(), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().BeEmpty("la autoridad se decide antes de tocar el lector, que deja traza en el Tenant de la Empresa contratista");
    }

    [Fact]
    public async Task Rechazar_un_Documento_de_otro_Tenant_que_la_autorizacion_no_cubre_responde_no_encontrado()
    {
        var resultado = await Registrar().Handle(ComandoRechazo(documento: Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rechazar_exige_motivo(string motivo)
    {
        new RegistrarEvidenciaInboundCommandValidator().Validate(ComandoRechazo(motivo))
            .Errors.Should().ContainSingle().Which.ErrorMessage.Should().Be("Indica el motivo del rechazo.");
        new RegistrarEvidenciaInboundCommandValidator().Validate(Comando()).IsValid.Should().BeTrue("Validar no lleva motivo");
    }

    private ObtenerColaValidacionInboundQueryHandler Cola(string? rol = "GestorCae", Guid? clienteVisible = null) =>
        ColaCon(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [clienteVisible ?? _cliente],
            empresaIdsVisibles: _empresas.ListaEmpresas.Select(e => e.Id).ToList()), rol);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cola_solo_muestra_decisiones_firmes_previas_del_mismo_requisito_y_Trabajador(bool rechazo)
    {
        var revision = new RevisionValidacionInbound(FallosValidacionInbound.Identidad | FallosValidacionInbound.Legibilidad, !rechazo);
        var comando = (rechazo ? ComandoRechazo() : Comando()) with { Revision = revision };
        (await Registrar().Handle(comando, CancellationToken.None)).EsExitoso.Should().BeTrue();
        var previa = _repositorio.Agregadas.Single();
        var decision = previa.RechazadaEnUtc ?? previa.ValidadaEnUtc;
        var actual = _lector.Documentos.Single() with
        {
            DocumentoId = Guid.NewGuid(),
            TipoDocumentoNombre = _tipoFormacion.Nombre,
            EvidenciaAnteriorId = previa.Id,
            SubidoUtc = decision.AddMinutes(1)
        };
        _lector.Documentos.Clear();
        _lector.Documentos.Add(actual);
        _lector.Documentos.Add(actual with { DocumentoId = Guid.NewGuid(), TrabajadorId = Guid.NewGuid() });
        _lector.Documentos.Add(actual with { DocumentoId = Guid.NewGuid(), TipoDocumentoNombre = "Sin correspondencia" });
        _lector.Documentos.Add(actual with { DocumentoId = Guid.NewGuid(), SoloConclusionAptitud = true });
        _lector.Documentos.Add(actual with { DocumentoId = Guid.NewGuid(), SubidoUtc = decision, EvidenciaAnteriorId = null });

        var cola = await Cola().Handle(new(), CancellationToken.None);

        cola.Should().HaveCount(5);
        cola.Single(d => d.DocumentoOrigenId == actual.DocumentoId).NuevaVersionEnRevision.Should().Be(!rechazo);
        cola.Where(d => d.DocumentoOrigenId != actual.DocumentoId).Should().OnlyContain(d => !d.NuevaVersionEnRevision);
        cola.Single(d => d.DocumentoOrigenId == actual.DocumentoId).Anteriores.Should().ContainSingle()
            .Which.Should().Be(new AntecedenteValidacionInboundDto(decision, previa.Estado, previa.CausaRechazo, previa.FechaEmision) { RevisionInicial = revision });
        cola.Where(d => d.DocumentoOrigenId != actual.DocumentoId).SelectMany(d => d.Anteriores).Should().BeEmpty();
    }

    [Fact]
    public async Task Una_revalidacion_posterior_a_la_subida_no_se_anticipa_ni_arrastra_la_causa_anterior()
    {
        (await Registrar().Handle(ComandoRechazo(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var previa = _repositorio.Agregadas.Single();
        var aceptada = previa.RechazadaEnUtc!.Value.AddHours(1);
        previa.Validar(Guid.NewGuid(), aceptada);
        var entreAmbas = _lector.Documentos.Single() with
        {
            DocumentoId = Guid.NewGuid(),
            TipoDocumentoNombre = _tipoFormacion.Nombre,
            SubidoUtc = aceptada.AddMinutes(-1)
        };
        var posterior = entreAmbas with { DocumentoId = Guid.NewGuid(), SubidoUtc = aceptada.AddMinutes(1) };
        _lector.Documentos.Clear();
        _lector.Documentos.Add(entreAmbas);
        _lector.Documentos.Add(posterior);

        var cola = await Cola().Handle(new(), CancellationToken.None);

        cola.Single(d => d.DocumentoOrigenId == entreAmbas.DocumentoId).Anteriores.Should().BeEmpty();
        cola.Single(d => d.DocumentoOrigenId == posterior.DocumentoId).Anteriores.Should().ContainSingle()
            .Which.Should().Be(new AntecedenteValidacionInboundDto(aceptada, EstadoEvidenciaInbound.Aceptada, null, previa.FechaEmision) { RevisionInicial = new RevisionValidacionInbound() });
    }

    private async Task<bool> EnCola() =>
        (await Cola().Handle(new(), CancellationToken.None)).Any(d => d.DocumentoOrigenId == _documento);

    private ParticipacionContratoAcceso Reincorporar(DateTime corte, TratamientoRequisitosReingreso tratamiento)
    {
        var hoy = DiaDeNegocio.De(corte);
        var empresa = _contrato.EmpresaContratistaId;
        _contrato.AnadirParticipacion(Guid.NewGuid(), _contrato.FechaInicio);
        _contrato.RetirarParticipacion(empresa, hoy.AddDays(-1), _gestor, corte.AddDays(-1));
        return _contrato.AnadirParticipacion(empresa, hoy, tratamiento, _gestor, corte);
    }

    [Fact]
    public async Task Una_evidencia_fechada_de_un_original_posterior_al_corte_responde_YaRegistrada()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var corte = Ahora.UtcDateTime.AddMinutes(-5);
        var vigente = Reincorporar(corte, TratamientoRequisitosReingreso.Rechazar);
        vigente.CorteRequisitosEnUtc.Should().Be(corte);
        _lector.Documentos[0] = _lector.Documentos[0] with { SubidoUtc = corte.AddSeconds(1) };
        (await Registrar().Handle(Comando(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _repositorio.Agregadas.Single().SubidoEnUtc.Should().Be(_lector.Documentos[0].SubidoUtc);
        _orden.Clear();

        var otra = await Registrar().Handle(Comando(), CancellationToken.None);

        otra.Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
        _orden.Should().BeEmpty();
        _repositorio.Agregadas.Should().ContainSingle();
    }

    [Theory]
    [InlineData(ConclusionAptitud.NoApto, false, 0, false)]
    [InlineData(ConclusionAptitud.NoApto, false, null, false)]
    [InlineData(ConclusionAptitud.NoApto, false, -1, true)]
    [InlineData(ConclusionAptitud.NoApto, true, 1, false)]
    [InlineData(ConclusionAptitud.NoApto, true, -1, true)]
    [InlineData(ConclusionAptitud.Apto, false, 1, true)]
    [InlineData(ConclusionAptitud.NoApto, false, null, true, 6)]
    [InlineData(ConclusionAptitud.NoApto, false, 1, true, 6)]
    [InlineData(ConclusionAptitud.NoApto, false, null, false, 12)]
    public async Task El_corte_solo_permite_recuperar_una_vez_el_certificado_sin_fecha_si_su_conclusion_pierde_efecto(
        ConclusionAptitud conclusion, bool rechazada, int? diasHastaVencimiento, bool recuperable, int? meses = null)
    {
        if (meses is not null)
        {
            var plantilla = PlantillaRequisitos.ParaCentro(_centro.Id);
            plantilla.AnadirRequisito(_tipoAptitud, null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, meses, null, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            _plantillas.Agregar(plantilla);
        }

        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var corte = Ahora.UtcDateTime.AddMinutes(-5);
        Reincorporar(corte, TratamientoRequisitosReingreso.Rechazar);
        var original = Documento(_documento, soloConclusion: true) with { SubidoUtc = corte.AddSeconds(1) };
        _lector.Documentos[0] = original;
        var anterior = EvidenciaInbound.Registrar(
            new(_contrato.Id, _tenantContratista, _documento, Guid.NewGuid()), _tipoAptitud.Id,
            new(original.TrabajadorId, "Ana Pérez", "12345678Z"), original.FechaEmision,
            diasHastaVencimiento is { } dias ? DiaDeNegocio.Hoy().AddDays(dias) : null,
            true, conclusion, new("apto.pdf", HuellaDelContenido), _gestor, corte.AddMinutes(1));
        if (rechazada)
            anterior.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Datos incorrectos", _gestor, corte.AddMinutes(2));
        _repositorio.Agregadas.Add(anterior);

        (await EnCola()).Should().Be(recuperable);
        var comando = Comando(_tipoAptitud, ConclusionAptitud.Apto);
        if (recuperable)
        {
            (await Registrar().Handle(comando, CancellationToken.None)).EsExitoso.Should().BeTrue();
            var nueva = _repositorio.Agregadas.Should().ContainSingle(e => e.EsRevalidacionPorCorte).Subject;
            nueva.SubidoEnUtc.Should().Be(original.SubidoUtc);
            (await EnCola()).Should().BeFalse();
        }

        _orden.Clear();
        (await Registrar().Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
        var veredicto = ComandoVeredicto() with { TipoDocumentoId = _tipoAptitud.Id };
        (await RegistrarVeredicto().Handle(veredicto, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
        _orden.Should().BeEmpty();
        _repositorio.Agregadas.Should().HaveCount(recuperable ? 2 : 1);
        anterior.SubidoEnUtc.Should().BeNull();
        anterior.ConclusionAptitud.Should().Be(conclusion);
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar, 1, false)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, -1, false)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, 0, false)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, 1, true)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, 1, true)]
    public async Task Solo_el_original_posterior_al_corte_recupera_una_evidencia_sin_fecha_y_respeta_deshacer(
        TratamientoRequisitosReingreso tratamiento, int segundos, bool recuperable)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var corte = Ahora.UtcDateTime.AddMinutes(-5);
        var vigente = Reincorporar(corte, tratamiento);
        var original = _lector.Documentos[0] with { SubidoUtc = corte.AddSeconds(segundos) };
        _lector.Documentos[0] = original;
        var anterior = EvidenciaInbound.Registrar(
            new(_contrato.Id, _tenantContratista, _documento, Guid.NewGuid()), _tipoFormacion.Id,
            new(original.TrabajadorId, "Ana Pérez", "12345678Z"), original.FechaEmision, original.FechaVencimiento,
            false, null, new("copia.pdf", HuellaDelContenido), _gestor, corte.AddMinutes(1));
        _repositorio.Agregadas.Add(anterior);

        (await EnCola()).Should().Be(recuperable);
        var primero = await RegistrarVeredicto().Handle(ComandoVeredicto(), CancellationToken.None);
        if (!recuperable)
        {
            primero.Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
            (await Registrar().Handle(Comando(), CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
            _originales.Aperturas.Should().BeEmpty();
            return;
        }

        vigente.AdmiteSubida(anterior.SubidoEnUtc).Should().BeFalse();
        primero.EsExitoso.Should().BeTrue();
        (await EnCola()).Should().BeFalse();
        (await Registrar().Handle(Comando(), CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.EnVentana);
        (await Deshacer(Ahora.AddSeconds(1)).Handle(new(primero.Valor), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await EnCola()).Should().BeTrue();

        var segundo = await RegistrarVeredicto(new RelojFijo(Ahora.AddSeconds(2))).Handle(ComandoVeredicto(), CancellationToken.None);
        segundo.EsExitoso.Should().BeTrue();
        await Materializar(Ahora.AddSeconds(13)).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
        var nueva = _repositorio.Agregadas.Should().ContainSingle(e => e.EsRevalidacionPorCorte).Subject;
        nueva.SubidoEnUtc.Should().Be(original.SubidoUtc);
        anterior.SubidoEnUtc.Should().BeNull();
        _veredictos.Lista.Single(v => v.Id == segundo.Valor).EvidenciaId.Should().Be(nueva.Id);
        (await EnCola()).Should().BeFalse();
        (await RegistrarVeredicto().Handle(ComandoVeredicto(), CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public async Task La_cola_y_la_validacion_tardia_respetan_la_subida_del_original(TratamientoRequisitosReingreso tratamiento)
    {
        var corte = new DateTime(2026, 3, 5, 12, 0, 0, DateTimeKind.Utc);
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(new DateTimeOffset(corte)));
        var hoy = new DateOnly(2026, 3, 5);
        var usuario = Guid.NewGuid();
        var anterior = _contrato.Participaciones.Single();
        (await Cola().Handle(new(), CancellationToken.None)).Should().ContainSingle();
        _contrato.AnadirParticipacion(Guid.NewGuid(), _contrato.FechaInicio);
        _contrato.RetirarParticipacion(anterior.EmpresaContratistaId, hoy.AddDays(-1), usuario, corte.AddDays(-1));
        var nueva = _contrato.AnadirParticipacion(anterior.EmpresaContratistaId, hoy, tratamiento, usuario, corte);
        var posterior = Documento(Guid.NewGuid(), soloConclusion: false, deTrabajador: false) with { SubidoUtc = corte.AddSeconds(1) };
        _lector.Documentos.Add(posterior);

        var cola = await Cola().Handle(new(), CancellationToken.None);

        var conserva = tratamiento == TratamientoRequisitosReingreso.Conservar;
        cola.Should().ContainSingle(d => d.DocumentoOrigenId == posterior.DocumentoId);
        cola.Any(d => d.DocumentoOrigenId == _documento).Should().Be(conserva);
        // Un veredicto ya iniciado puede materializarse después del reingreso.
        (await Registrar().Handle(Comando(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var evidencia = _repositorio.Agregadas.Single();
        evidencia.SubidoEnUtc.Should().Be(_lector.Documentos[0].SubidoUtc);
        nueva.AdmiteSubida(evidencia.SubidoEnUtc).Should().Be(conserva);
        anterior.AdmiteSubida(evidencia.SubidoEnUtc).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cola_conserva_los_pares_y_solo_nombra_a_la_Empresa_de_la_Participacion_vigente_del_Tenant_TEC(
        bool mismoTenantTec)
    {
        // En Madrid ya es el día 25. La primera Participación se retira hoy y la misma Empresa vuelve mañana.
        var ahora = new DateTimeOffset(2026, 10, 24, 22, 30, 0, TimeSpan.Zero);
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(ahora));
        var hoy = new DateOnly(2026, 10, 25);
        var deEmpresa = Documento(Guid.NewGuid(), soloConclusion: false, deTrabajador: false);
        _lector.Documentos.Add(deEmpresa);
        var antes = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);
        antes.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_contrato.Id, _documento), (_contrato.Id, deEmpresa.DocumentoId)]);

        var otra = new Empresa("Cimentaciones Cinca", "B10380202");
        _empresas.ListaEmpresas.Add(otra);
        var segunda = _contrato.AnadirParticipacion(otra.Id, hoy);
        VincularEnMemoria(segunda, mismoTenantTec ? _tenantContratista : Guid.NewGuid());
        _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, hoy, Guid.NewGuid(), ahora.UtcDateTime);
        _contrato.AnadirParticipacion(_contrato.EmpresaContratistaId, hoy.AddDays(1), TratamientoRequisitosReingreso.Conservar, Guid.NewGuid(), ahora.UtcDateTime);

        var despues = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        despues.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            antes.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)));
        var nombre = mismoTenantTec ? otra.RazonSocial : null;
        var cif = mismoTenantTec ? otra.Cif : null;
        despues.Should().OnlyContain(d => d.EmpresaContratista == nombre && d.CifEmpresaContratista == cif);
        var sujeto = despues.Single(d => d.DocumentoOrigenId == deEmpresa.DocumentoId);
        sujeto.Titular.Should().Be(nombre);
        sujeto.Identificador.Should().Be(cif);
        despues.Single(d => d.DocumentoOrigenId == _documento).Titular.Should().Be("Ana Pérez");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cola_con_varias_Participaciones_vigentes_del_mismo_Tenant_TEC_exige_acuerdo_sin_duplicar(
        bool mismaEmpresa)
    {
        var deEmpresa = Documento(Guid.NewGuid(), soloConclusion: false, deTrabajador: false);
        _lector.Documentos.Add(deEmpresa);
        var otra = new Empresa("Cimentaciones Cinca", "B10380202");
        _empresas.ListaEmpresas.Add(otra);
        var segunda = _contrato.AnadirParticipacion(otra.Id, _contrato.FechaInicio);
        VincularEnMemoria(segunda, _tenantContratista);
        if (mismaEmpresa)
            typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.EmpresaContratistaId))!
                .SetValue(segunda, _contrato.EmpresaContratistaId);

        var cola = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_contrato.Id, _documento), (_contrato.Id, deEmpresa.DocumentoId)]);
        var nombre = mismaEmpresa ? "Contratista de prueba" : null;
        var cif = mismaEmpresa ? "B12345674" : null;
        cola.Should().OnlyContain(d => d.EmpresaContratista == nombre && d.CifEmpresaContratista == cif);
        var sujeto = cola.Single(d => d.DocumentoOrigenId == deEmpresa.DocumentoId);
        sujeto.Titular.Should().Be(nombre);
        sujeto.Identificador.Should().Be(cif);
    }

    // El disparador solo vincula hoy la Empresa contratista de compatibilidad. El segundo vínculo se simula solo aquí.
    private static void VincularEnMemoria(ParticipacionContratoAcceso participacion, Guid tenantTecId) =>
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(participacion, tenantTecId);

    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen, false)]
    [InlineData(PapelActivo.Inbound, true)]
    public async Task La_cola_conserva_los_documentos_y_solo_nombra_a_la_Empresa_si_el_papel_lo_permite(
        PapelActivo papel, bool presentable)
    {
        var deEmpresa = Documento(Guid.NewGuid(), soloConclusion: false, deTrabajador: false);
        _lector.Documentos.Add(deEmpresa);
        var sinEmpresa = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], empresaIdsVisibles: []);

        var cola = await ColaCon(sinEmpresa, papel: papel).Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        var nombre = presentable ? "Contratista de prueba" : null;
        var cif = presentable ? "B12345674" : null;
        cola.Should().HaveCount(2).And.OnlyContain(d => d.EmpresaContratista == nombre && d.CifEmpresaContratista == cif);
        var empresa = cola.Single(d => d.DocumentoOrigenId == deEmpresa.DocumentoId);
        empresa.Titular.Should().Be(nombre);
        empresa.Identificador.Should().Be(cif);
        var trabajador = cola.Single(d => d.DocumentoOrigenId == _documento);
        trabajador.Titular.Should().Be("Ana Pérez");
        trabajador.Identificador.Should().Be("12345678Z");
    }

    [Fact]
    public async Task La_cola_lista_los_Documentos_autorizados_sin_evidencia_y_el_tipo_del_catalogo_propio_por_su_nombre()
    {
        _lector.Documentos.Clear();
        var conTipo = Documento(Guid.NewGuid(), soloConclusion: false) with { TipoDocumentoNombre = "formación prl " };
        var sinTipo = Documento(Guid.NewGuid(), soloConclusion: false) with { TipoDocumentoNombre = "Tipo que el Tenant TCE no tiene" };
        var deEmpresa = Documento(Guid.NewGuid(), soloConclusion: false, deTrabajador: false) with { TipoDocumentoNombre = "Formación PRL" };
        var tipoMedico = Documento(Guid.NewGuid(), soloConclusion: false) with { TipoDocumentoNombre = "Certificado de aptitud médica" };
        _lector.Documentos.AddRange([conTipo, sinTipo, deEmpresa, tipoMedico]);

        var cola = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Select(c => c.DocumentoOrigenId).Should().BeEquivalentTo(
            [conTipo.DocumentoId, sinTipo.DocumentoId, deEmpresa.DocumentoId, tipoMedico.DocumentoId]);
        cola.Single(c => c.DocumentoOrigenId == tipoMedico.DocumentoId).SoloConclusionAptitud.Should().BeTrue(
            "si el tipo del Tenant TCE es de solo conclusión, el Command la pediría: la pantalla no debe ofrecer Validar sin ella");
        cola.Where(c => c.DocumentoOrigenId != tipoMedico.DocumentoId).Should().OnlyContain(c => !c.SoloConclusionAptitud);
        cola.Should().OnlyContain(c => c.ContratoAccesoId == _contrato.Id && c.Centro == "Planta Zaragoza Norte"
                                       && c.EmpresaContratista == "Contratista de prueba");
        cola.Single(c => c.DocumentoOrigenId == conTipo.DocumentoId).Should().Match<DocumentoPendienteInboundDto>(
            c => c.TipoDocumentoId == _tipoFormacion.Id && c.Titular == "Ana Pérez" && c.Identificador == "12345678Z");
        cola.Single(c => c.DocumentoOrigenId == sinTipo.DocumentoId).TipoDocumentoId.Should().BeNull();
        cola.Single(c => c.DocumentoOrigenId == deEmpresa.DocumentoId).Should().Match<DocumentoPendienteInboundDto>(
            c => c.TrabajadorId == null && c.Titular == "Contratista de prueba" && c.Identificador == "B12345674"
                 && c.TipoDocumentoId == null,
            "«Formación PRL» es un tipo de Trabajador en el Tenant TCE: no lleva un Documento de Empresa");
    }

    [Fact]
    public async Task La_cola_conserva_la_subida_de_cada_version_con_la_misma_emision_y_vencimiento()
    {
        var otro = OtroCentro().Id;
        var primero = _lector.Documentos.Single();
        var segundo = Documento(Guid.NewGuid(), soloConclusion: false) with
        {
            TipoDocumentoNombre = _tipoFormacion.Nombre,
            SubidoUtc = primero.SubidoUtc.AddHours(3),
            SubidoPorQuienLee = true
        };
        _lector.Documentos.Add(segundo);

        var cola = await ColaLoteAsync();

        cola.Should().HaveCount(4);
        foreach (var fila in cola)
        {
            var original = _lector.Documentos.Single(d => d.DocumentoId == fila.DocumentoOrigenId);
            fila.SubidoUtc.Should().Be(original.SubidoUtc);
            fila.SubidoPorQuienValida.Should().Be(original.SubidoPorQuienLee);
            fila.FechaEmision.Should().Be(FechasDelOriginal.Emision);
            fila.FechaVencimiento.Should().Be(FechasDelOriginal.Vencimiento);
            if (original.SubidoPorQuienLee)
                fila.GrupoElegible.Should().BeNull();
            else
                fila.GrupoElegible!.Contratos.Should().BeEquivalentTo([_contrato.Id, otro]);
        }
    }

    [Fact]
    public async Task La_cola_lleva_la_marca_de_D12_de_cada_Documento_y_no_quita_la_fila()
    {
        _lector.Documentos.Clear();
        var propio = Documento(Guid.NewGuid(), soloConclusion: false) with { SubidoPorQuienLee = true };
        var ajeno = Documento(Guid.NewGuid(), soloConclusion: false);
        _lector.Documentos.AddRange([propio, ajeno]);

        var cola = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Single(c => c.DocumentoOrigenId == propio.DocumentoId).SubidoPorQuienValida.Should().BeTrue(
            "la fila sigue en la cola, señalada, porque quien la subió todavía puede rechazarla");
        cola.Single(c => c.DocumentoOrigenId == ajeno.DocumentoId).SubidoPorQuienValida.Should().BeFalse();
    }

    [Fact]
    public async Task La_cola_empareja_por_nombre_y_ambito_e_ignora_los_tipos_archivados()
    {
        // Un tipo de Empresa y uno archivado con el mismo nombre: ninguno de los dos es candidato para un Documento de
        // Trabajador, así que la coincidencia sigue siendo única.
        var deEmpresa = new TipoDocumento("Formación PRL", 12, aplicaVencimientoAutomatico: true, orden: 4,
            AmbitoAplicacion.Empresa, sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        var archivado = new TipoDocumento("Formación PRL", 12, aplicaVencimientoAutomatico: true, orden: 5,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        archivado.Archivar(sustituto: null);
        _tipos.ListaTiposDocumento.AddRange([deEmpresa, archivado]);
        _lector.Documentos.Clear();
        var deTrabajador = Documento(Guid.NewGuid(), soloConclusion: false) with { TipoDocumentoNombre = "Formación PRL" };
        var deLaEmpresa = Documento(Guid.NewGuid(), soloConclusion: false, deTrabajador: false) with { TipoDocumentoNombre = "Formación PRL" };
        _lector.Documentos.AddRange([deTrabajador, deLaEmpresa]);

        var cola = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Single(c => c.DocumentoOrigenId == deTrabajador.DocumentoId).TipoDocumentoId.Should().Be(_tipoFormacion.Id);
        cola.Single(c => c.DocumentoOrigenId == deLaEmpresa.DocumentoId).TipoDocumentoId.Should().Be(deEmpresa.Id);
    }

    [Fact]
    public async Task Con_dos_tipos_activos_del_mismo_nombre_y_ambito_la_fila_va_sin_tipo()
    {
        _tipos.ListaTiposDocumento.Add(new TipoDocumento(" formación prl", 12, aplicaVencimientoAutomatico: true, orden: 4,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales));
        _lector.Documentos.Clear();
        _lector.Documentos.Add(Documento(Guid.NewGuid(), soloConclusion: false) with { TipoDocumentoNombre = "Formación PRL" });

        var cola = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Single().TipoDocumentoId.Should().BeNull(
            "sin coincidencia única no se elige un tipo por su Id: el veredicto espera a que el catálogo lo resuelva");
    }

    [Fact]
    public async Task La_cola_no_vuelve_a_listar_un_Documento_ya_validado_ni_uno_ya_rechazado()
    {
        var rechazado = Guid.NewGuid();
        var pendiente = Guid.NewGuid();
        _lector.Documentos.AddRange([Documento(rechazado, soloConclusion: false), Documento(pendiente, soloConclusion: false)]);
        (await Registrar().Handle(Comando(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await Registrar().Handle(ComandoRechazo(documento: rechazado), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var cola = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Select(c => c.DocumentoOrigenId).Should().Equal(pendiente);
    }

    [Theory]
    [InlineData("GestorCae", false)]
    [InlineData("Consulta", true)]
    public async Task La_cola_fuera_de_cartera_o_sin_rol_que_valida_esta_vacia_y_no_toca_el_lector(string rol, bool clienteDeLaCartera)
    {
        var cola = await Cola(rol, clienteDeLaCartera ? _cliente : Guid.NewGuid()).Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Should().BeEmpty();
        _lector.Llamadas.Should().BeEmpty("sin autoridad no se lista ni se deja traza en el Tenant de la Empresa contratista");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cola_decide_la_autoridad_de_cada_contrato_y_no_lee_el_contrato_de_un_Cliente_empresarial_fuera_de_cartera(
        bool elAjenoVaPrimero)
    {
        // Mismo Tenant TCE, otro Cliente empresarial que la Asignación de Cartera no cubre: la función SQL no mira la cartera,
        // así que solo la autoridad de cada contrato (LegiblesAsync, en la consulta) separa a los dos. Se prueba en los dos órdenes.
        var otroCliente = Guid.NewGuid();
        var centroAjeno = new Centro(otroCliente, otroCliente, nombre: "Almacén ajeno", codigoCentro: "AJ-1",
            direccion: "Calle de prueba, 2", contacto: null, contratoVigenteHasta: null);
        _centros.ListaCentros.Add(centroAjeno);
        var ajeno = ContratoAcceso.Crear(otroCliente, centroAjeno.Id, _empresas.ListaEmpresas[0].Id, new DateOnly(2026, 3, 1), null, null);
        ajeno.VincularTenantContratista(_tenantContratista);
        if (elAjenoVaPrimero)
            _contratos.ListaContratos.Insert(0, ajeno);
        else
            _contratos.ListaContratos.Add(ajeno);

        var cola = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Should().NotBeEmpty().And.OnlyContain(c => c.ContratoAccesoId == _contrato.Id);
        _lector.Llamadas.Should().Equal("ListadoAgrupado");
        _lector.ContratosLeidos.Should().Equal([_contrato.Id], "el contrato fuera de cartera no se lee ni deja traza");
    }

    [Fact]
    public async Task La_cola_distingue_la_s_larga_al_agrupar_y_buscar_dentro_del_mismo_ambito_documental()
    {
        var tipo = new TipoDocumento("Certificado sanitario", 12, true, 6, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Add(tipo);
        var conSLarga = Documento(Guid.NewGuid(), soloConclusion: false) with { TipoDocumentoNombre = "Certificado ſanitario" };
        var conS = Documento(Guid.NewGuid(), soloConclusion: false) with { TipoDocumentoNombre = " certificado sanitario " };
        _lector.Documentos.AddRange([conSLarga, conS]);

        var sinTipoConSLarga = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        sinTipoConSLarga.Single(d => d.DocumentoOrigenId == conSLarga.DocumentoId).TipoDocumentoId.Should().BeNull();
        sinTipoConSLarga.Single(d => d.DocumentoOrigenId == conS.DocumentoId).TipoDocumentoId.Should().Be(tipo.Id);

        var tipoConSLarga = new TipoDocumento("Certificado ſanitario", 12, true, 7, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Add(tipoConSLarga);

        var conAmbos = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        conAmbos.Single(d => d.DocumentoOrigenId == conSLarga.DocumentoId).TipoDocumentoId.Should().Be(tipoConSLarga.Id);
        conAmbos.Single(d => d.DocumentoOrigenId == conS.DocumentoId).TipoDocumentoId.Should().Be(tipo.Id);
    }

    private ObtenerColaValidacionInboundQueryHandler ColaCon(
        AlcanceDatosServiceFalso alcance, string? rol = "GestorCae", PapelActivo papel = PapelActivo.TenantDeOrigen) =>
        new(_contratos, alcance, new UsuarioLecturaInboundFalso(papel, rol, _gestor), _lector,
            new EvidenciasQueryContextFalso(_repositorio.Agregadas), new Requisitos.PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, _empresas, _centros, new AutorizacionInboundQuePermite(),
            new VeredictosQueryContextFalso(_veredictos.Lista));

    private ContratoAcceso ContratoDeOtroClienteEmpresarial()
    {
        var otroCliente = Guid.NewGuid();
        var centroAjeno = new Centro(otroCliente, otroCliente, nombre: "Almacén ajeno", codigoCentro: "AJ-2",
            direccion: "Calle de prueba, 4", contacto: null, contratoVigenteHasta: null);
        _centros.ListaCentros.Add(centroAjeno);
        var ajeno = ContratoAcceso.Crear(otroCliente, centroAjeno.Id, _empresas.ListaEmpresas[0].Id, new DateOnly(2026, 3, 1), null, null);
        ajeno.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(ajeno);
        return ajeno;
    }

    [Fact]
    public async Task La_cola_con_la_cartera_sin_recorte_lista_tambien_el_contrato_de_otro_Cliente_empresarial()
    {
        // Rama «cartera nula» de LegiblesAsync (H-5): sin recorte entran todos los contratos del Tenant, como con PuedeLeerAsync.
        var ajeno = ContratoDeOtroClienteEmpresarial();

        var cola = await ColaCon(new AlcanceDatosServiceFalso(tieneAccesoTotal: true))
            .Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Select(c => c.ContratoAccesoId).Should().Contain([_contrato.Id, ajeno.Id]);
        _lector.Llamadas.Should().Equal("ListadoAgrupado");
        _lector.ContratosLeidos.Should().BeEquivalentTo([_contrato.Id, ajeno.Id]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Si_el_contrato_cambia_durante_la_lectura_la_cola_se_relee_y_nunca_se_entrega_como_vacia(int cambios)
    {
        var pendientes = cambios;
        _lector.AlListar = () =>
        {
            if (pendientes-- > 0)
                typeof(EntidadBase).GetProperty(nameof(EntidadBase.Version))!.SetValue(_contrato, Guid.NewGuid());
        };

        var lectura = () => Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        if (cambios == 1)
            (await lectura()).Should().Contain(d => d.ContratoAccesoId == _contrato.Id && d.DocumentoOrigenId == _documento);
        else
            await lectura.Should().ThrowAsync<ColaValidacionCambianteException>();
        _lector.Llamadas.Should().Equal("ListadoAgrupado", "ListadoAgrupado");
    }

    [Fact]
    public async Task Una_cola_que_sale_sin_filas_tambien_se_relee_si_el_contrato_ha_cambiado()
    {
        var documentos = _lector.Documentos.ToList();
        _lector.Documentos.Clear();
        _lector.AlListar = () =>
        {
            if (_lector.Llamadas.Count == 1)
                typeof(EntidadBase).GetProperty(nameof(EntidadBase.Version))!.SetValue(_contrato, Guid.NewGuid());
            else
                _lector.Documentos.AddRange(documentos);
        };

        var cola = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Should().Contain(d => d.ContratoAccesoId == _contrato.Id && d.DocumentoOrigenId == _documento);
    }

    [Fact]
    public async Task Si_el_contrato_sale_de_la_cartera_durante_la_lectura_la_cola_se_entrega_sin_el()
    {
        // Los dos contratos siguen existiendo: lo único que deja fuera al otro en la relectura es la Asignación de Cartera.
        var otro = ContratoDeOtroClienteEmpresarial();
        var cartera = new CarteraQueCambia { Clientes = [_cliente, otro.ClienteEmpresarialId] };
        _lector.AlListar = () => cartera.Clientes = [_cliente];

        var cola = await ColaCon(cartera).Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Should().NotBeEmpty().And.OnlyContain(d => d.ContratoAccesoId == _contrato.Id);
        _lector.Llamadas.Should().Equal("ListadoAgrupado", "ListadoAgrupado");
        _lector.ContratosLeidos.Should().HaveCount(3);
        _lector.ContratosLeidos.Take(2).Should().BeEquivalentTo([_contrato.Id, otro.Id]);
        _lector.ContratosLeidos[2].Should().Be(_contrato.Id, "la relectura no pide ni deja traza del contrato fuera de cartera");
    }

    /// <summary>Una Asignación de Cartera que cambia entre dos lecturas y, como el servicio real, recuerda la suya hasta que la invalidan.</summary>
    private sealed class CarteraQueCambia() : AlcanceDatosServiceFalso(tieneAccesoTotal: false), IInvalidadorAlcance
    {
        private IReadOnlyList<Guid>? _recordada;

        public IReadOnlyList<Guid> Clientes { get; set; } = [];

        public void Invalidar() => _recordada = null;

        public override Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>?>(_recordada ??= Clientes);
    }

    [Fact]
    public async Task La_cola_con_la_cartera_vacia_esta_vacia_y_no_toca_el_lector()
    {
        // Una lista vacía no es «sin recorte»: no ve ningún contrato (H-5, la rama que sería una fuga si se confundiera con null).
        ContratoDeOtroClienteEmpresarial();

        var cola = await ColaCon(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []))
            .Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Should().BeEmpty();
        _lector.Llamadas.Should().BeEmpty("sin contratos legibles no se deja traza en el Tenant de la Empresa contratista");
    }

    public static TheoryData<string?, string> CasosDeParidad()
    {
        var datos = new TheoryData<string?, string>();
        foreach (var rol in new[] { "GestorCae", "Consulta", "Cliente", null })
            foreach (var cartera in new[] { "sin recorte", "vacia", "la suya", "otra" })
                datos.Add(rol, cartera);
        return datos;
    }

    [Theory]
    [MemberData(nameof(CasosDeParidad))]
    public async Task LegiblesAsync_da_para_cada_contrato_lo_mismo_que_PuedeLeerAsync(string? rol, string cartera)
    {
        // «Quien cambie una tiene que cambiar la otra»: la forma de lista y la de un contrato deciden igual para cada rol y
        // cada forma de cartera, también con un contrato de otro Cliente empresarial en el mismo Tenant.
        var ajeno = ContratoDeOtroClienteEmpresarial();
        var alcance = cartera switch
        {
            "sin recorte" => new AlcanceDatosServiceFalso(tieneAccesoTotal: true),
            "vacia" => new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []),
            "la suya" => Alcance(_cliente),
            _ => Alcance(Guid.NewGuid()),
        };
        var usuario = new UsuarioConRol(rol);

        var legibles = (await LecturaInboundAutoridad.LegiblesAsync(_contratos.ContratosAcceso, alcance, usuario, CancellationToken.None))
            .Select(c => c.Id).ToList();

        foreach (var contrato in new[] { _contrato, ajeno })
        {
            var puede = await LecturaInboundAutoridad.PuedeLeerAsync(contrato.Id, _contratos, alcance, usuario, CancellationToken.None);
            legibles.Contains(contrato.Id).Should().Be(puede, $"rol {rol ?? "ninguno"}, cartera {cartera}, contrato {contrato.Id}");
        }
    }

    [Fact]
    public async Task La_cola_con_dos_contratos_cita_la_Empresa_y_el_Centro_de_cada_uno_y_no_mezcla_sus_evidencias()
    {
        // H-5: las evidencias, las Empresas contratistas y los Centros se leen una vez para todos los contratos. Cada fila tiene
        // que seguir llevando los de su contrato, y una evidencia de un contrato no quita el Documento de la cola del otro.
        var otraEmpresa = new Empresa("Otra contratista", "A58818501");
        _empresas.ListaEmpresas.Add(otraEmpresa);
        var otroCentro = new Centro(_cliente, _cliente, nombre: "Almacén Huesca", codigoCentro: "HU-1",
            direccion: "Calle de prueba, 3", contacto: null, contratoVigenteHasta: null);
        _centros.ListaCentros.Add(otroCentro);
        var otro = ContratoAcceso.Crear(_cliente, otroCentro.Id, otraEmpresa.Id, new DateOnly(2026, 3, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        (await Registrar().Handle(Comando(), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var cola = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Should().ContainSingle(c => c.DocumentoOrigenId == _documento)
            .Which.Should().Match<DocumentoPendienteInboundDto>(c => c.ContratoAccesoId == otro.Id
                && c.EmpresaContratista == "Otra contratista" && c.CifEmpresaContratista == "A58818501"
                && c.Centro == "Almacén Huesca");
        cola.Where(c => c.ContratoAccesoId == _contrato.Id).Should().NotContain(c => c.DocumentoOrigenId == _documento,
            "ya tiene evidencia en su propio contrato");
        _lector.ContratosLeidos.Should().Contain([_contrato.Id, otro.Id]);
    }

    [Fact]
    public async Task La_cola_sin_autorizacion_vigente_hoy_no_lista_los_Documentos()
    {
        _lector.Autorizacion = _lector.Autorizacion! with { VigenteHoy = false, Revocada = true };

        var cola = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        cola.Should().BeEmpty();
        _lector.Llamadas.Should().Equal("ListadoAgrupado");
        _lector.ContratosLeidos.Should().Equal(_contrato.Id);
    }

    private sealed class SerializacionFechasFalsa(LectorFalso lector) : ISerializacionFechasDocumentoOriginal
    {
        public HashSet<Guid> ContratosSinAsignacion { get; } = [];

        public Task<bool> CoincideIdentidadBajoBloqueoAsync(Guid tenantOrigen, Guid contratoId, Guid documentoId,
            Guid trabajadorId, NumeroIdentidadVisto vista, CancellationToken dentro) =>
            Task.FromResult(lector.Documentos.Any(d => d.DocumentoId == documentoId && d.TrabajadorId == trabajadorId
                && vista.CoincideCon(d.TrabajadorDni)));

        public Task<FechasDocumentoOriginalBloqueado?> BloquearAsync(
            Guid contratoAccesoId, Guid documentoId, string? referenciaArchivoAutorizado, CancellationToken dentro)
        {
            if (ContratosSinAsignacion.Contains(contratoAccesoId))
                return Task.FromResult<FechasDocumentoOriginalBloqueado?>(null);
            var fila = lector.Documentos.SingleOrDefault(d => d.DocumentoId == documentoId);
            return Task.FromResult<FechasDocumentoOriginalBloqueado?>(fila is null ? null :
                new(fila.FechaEmision, fila.FechaVencimiento, !fila.SoloConclusionAptitud && referenciaArchivoAutorizado == lector.Referencia));
        }

        public Action? AntesDeListar { get; set; }
        public Action? AntesDeBloquear { get; set; }
        public Exception? FalloAntesDeConfirmar { get; set; }
        public Exception? FalloConConfirmacionPosible { get; set; }

        public async Task<TResult> EjecutarAsync<TResult>(
            Guid contratoAccesoId, Guid documentoId, string? referenciaArchivoAutorizado,
            Func<CancellationToken, Task<TResult?>> comprobarCartera,
            Func<DocumentoInboundDto?, FechasDocumentoOriginalBloqueado?, CancellationToken, Task<TResult>> operacion,
            CancellationToken cancellationToken, Action? confirmarOConservarEfectos = null, bool esCertificadoAptitud = false) where TResult : Result
        {
            if (await comprobarCartera(cancellationToken) is { } negativa)
                return negativa;
            AntesDeListar?.Invoke();
            var documentos = await lector.DocumentosAutorizadosAsync(contratoAccesoId, cancellationToken);
            var listado = documentos.SingleOrDefault(d => d.DocumentoId == documentoId);
            AntesDeBloquear?.Invoke();
            var fila = listado is null || ContratosSinAsignacion.Contains(contratoAccesoId)
                ? null : lector.Documentos.SingleOrDefault(d => d.DocumentoId == documentoId);
            var coincideArchivo = referenciaArchivoAutorizado is not null && referenciaArchivoAutorizado == lector.Referencia
                && fila?.SoloConclusionAptitud == esCertificadoAptitud;
            var bloqueado = fila is null ? null : new FechasDocumentoOriginalBloqueado(fila.FechaEmision, fila.FechaVencimiento, coincideArchivo);
            if (await comprobarCartera(cancellationToken) is { } revocada)
                return revocada;
            var resultado = await operacion(listado, bloqueado, cancellationToken);
            if (FalloAntesDeConfirmar is { } antesDeConfirmar)
                throw antesDeConfirmar;
            if (resultado.EsExitoso)
                confirmarOConservarEfectos?.Invoke();
            if (FalloConConfirmacionPosible is { } confirmacionPosible)
                throw confirmacionPosible;
            return resultado;
        }
    }

    private sealed class LectorFalso(List<string> orden) : ILectorDocumentosInbound
    {
        public List<string> Llamadas { get; } = [];
        public List<Guid> ContratosLeidos { get; } = [];
        public List<DocumentoInboundDto> Documentos { get; } = [];
        /// <summary>Lo que otra transacción confirma mientras se listan los originales.</summary>
        public Action? AlListar { get; set; }
        public string? Referencia { get; set; }
        public Guid TenantPropietario { get; set; }
        public bool? SoloConclusionEnLaApertura { get; set; }
        public bool HabiaTransaccionAmbiental { get; private set; }

        public AutorizacionInboundDto? Autorizacion { get; set; } =
            new(Guid.NewGuid(), new DateOnly(2026, 3, 1), null, false, VigenteHoy: true, true, 1);
        public HashSet<Guid> ContratosSinAutorizacion { get; } = [];
        public Action? DespuesDeListar { get; set; }

        private void Apuntar(string llamada)
        {
            HabiaTransaccionAmbiental |= Transaction.Current is not null;
            Llamadas.Add(llamada);
            orden.Add(llamada);
        }

        public Task<AutorizacionInboundDto?> AutorizacionDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default)
        {
            Apuntar("Autorizacion");
            ContratosLeidos.Add(contratoAccesoId);
            return Task.FromResult(ContratosSinAutorizacion.Contains(contratoAccesoId) ? null : Autorizacion);
        }

        public Task<IReadOnlyList<DocumentoInboundDto>> DocumentosAutorizadosAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default)
        {
            Apuntar("Documentos");
            ContratosLeidos.Add(contratoAccesoId);
            var listado = Documentos.ToList();
            DespuesDeListar?.Invoke();
            return Task.FromResult<IReadOnlyList<DocumentoInboundDto>>(listado);
        }

        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>>> DocumentosAutorizadosAsync(
            IReadOnlyCollection<Guid> contratoAccesoIds, CancellationToken cancellationToken = default)
        {
            Apuntar("ListadoAgrupado");
            AlListar?.Invoke();
            ContratosLeidos.AddRange(contratoAccesoIds);
            return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>>>(contratoAccesoIds
                .Where(id => Autorizacion is { VigenteHoy: true } && !ContratosSinAutorizacion.Contains(id) && Documentos.Count > 0)
                .ToDictionary(id => id, _ => (IReadOnlyList<DocumentoInboundDto>)Documentos.ToList()));
        }

        /// <summary>La apertura ya no está autorizada (sin fila): la autorización o la cartera cambiaron tras el listado.</summary>
        public bool AperturaSinAutorizacion { get; set; }

        public Task<ArchivoInboundDto?> ArchivoAutorizadoAsync(Guid contratoAccesoId, Guid documentoId, CancellationToken cancellationToken = default)
        {
            Apuntar("Archivo");
            return Task.FromResult<ArchivoInboundDto?>(AperturaSinAutorizacion
                ? null
                : new(documentoId, TenantPropietario, Referencia, SoloConclusionEnLaApertura
                    ?? Documentos.SingleOrDefault(d => d.DocumentoId == documentoId)?.SoloConclusionAptitud ?? false));
        }
    }

    private sealed class AlmacenDelTenantFalso(List<string> orden) : IFileStorageService
    {
        public List<(string Referencia, byte[] Contenido)> Guardados { get; } = [];
        public List<string> Eliminados { get; } = [];
        public Action? DespuesDeCopiar { get; set; }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            using var memoria = new MemoryStream();
            contenido.CopyTo(memoria);
            var referencia = $"tenant-del-cliente-empresarial/{Guid.NewGuid():N}{Path.GetExtension(nombreArchivoOriginal)}";
            Guardados.Add((referencia, memoria.ToArray()));
            orden.Add("GuardarCopia");
            DespuesDeCopiar?.Invoke();
            return Task.FromResult(referencia);
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("El registro no abre nada del almacenamiento del Tenant del Cliente empresarial.");

        public Exception? ExcepcionAlEliminar { get; set; }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Eliminados.Add(identificador);
            return ExcepcionAlEliminar is { } excepcion ? throw excepcion : Task.CompletedTask;
        }
    }

    private sealed class RegistroFalso : ILogger<RegistrarEvidenciaInboundCommandHandler>
    {
        public List<(LogLevel Nivel, Exception? Excepcion)> Entradas { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entradas.Add((logLevel, exception));
    }

    private sealed class UnidadDeTrabajoFalsa(List<string> orden) : IUnitOfWork
    {
        public Exception? ExcepcionAlGuardar { get; set; }

        /// <summary>Lo que el guardado vería en ese instante (el interceptor de auditoría serializa aquí cada fila Added).</summary>
        public Action? AlGuardar { get; set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            AlGuardar?.Invoke();
            orden.Add("SaveChanges");
            return ExcepcionAlGuardar is { } excepcion ? throw excepcion : Task.FromResult(1);
        }
    }

    private sealed class RepositorioFalso : IEvidenciaInboundRepository, IRevisionIdentidadInbound
    {
        public Guid? Pendiente { get; set; }
        public Task<bool> PendienteAsync(Guid evidenciaId, CancellationToken ct) => Task.FromResult(Pendiente == evidenciaId);

        public List<(Guid ContratoId, Guid EvidenciaId, EstadoEvidenciaInbound Estado)> EventosDeVeredicto { get; } = [];
        public List<EvidenciaInbound> Agregadas { get; } = [];

        public Task RegistrarCambioDeVeredictoAsync(EvidenciaInbound evidencia, CancellationToken cancellationToken)
        {
            EventosDeVeredicto.Add((evidencia.ContratoAccesoId, evidencia.Id, evidencia.Estado));
            return Task.CompletedTask;
        }

        public List<EstadoEvidenciaInbound> EstadosAlAgregar { get; } = [];

        public Task<EvidenciaInbound?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Agregadas.FirstOrDefault(e => e.Id == id));

        public Task<EvidenciaInbound?> ObtenerVigentePorIdAsync(Guid id, CancellationToken cancellationToken) =>
            ObtenerPorIdAsync(id, cancellationToken);

        public Task AgregarAsync(EvidenciaInbound evidencia, CancellationToken cancellationToken)
        {
            EstadosAlAgregar.Add(evidencia.Estado);
            Agregadas.Add(evidencia);
            return Task.CompletedTask;
        }
    }

    private sealed class EvidenciasQueryContextFalso(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class UsuarioConRol(string? rol) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(rol);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
