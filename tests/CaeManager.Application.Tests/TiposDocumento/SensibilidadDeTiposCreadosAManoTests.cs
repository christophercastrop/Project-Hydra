using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Common;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.TiposDocumento.Commands.CrearTipoDocumento;
using CaeManager.Application.TiposDocumento.Commands.EditarTipoDocumento;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.TiposDocumento;

/// <summary>
/// Un tipo de ámbito Trabajador creado a mano nace legible, salvo que su nombre o un alias sugiera información médica; al
/// editarlo solo puede ganar protección (Chris, 2026-12-19).
/// </summary>
public class SensibilidadDeTiposCreadosAManoTests
{
    [Theory]
    [InlineData(AmbitoAplicacion.Empresa, "Declaración anual", "DA", null, true)]
    [InlineData(AmbitoAplicacion.Trabajador, "Permiso", "PT", null, true)]
    [InlineData(AmbitoAplicacion.Empresa, "Informe médico", "DA", null, false)]
    [InlineData(AmbitoAplicacion.Empresa, "Permiso", "Aptitud médica", null, false)]
    [InlineData(AmbitoAplicacion.Trabajador, "Permiso", "PT", "Diagnóstico", false)]
    [InlineData(AmbitoAplicacion.Vehiculo, "Permiso", "PT", null, false)]
    public void La_declaracion_necesita_autoria_y_ausencia_de_indicios(AmbitoAplicacion ambito,
        string nombre, string alias, string? detalle, bool admisible)
    {
        var autor = ActorAuditoria.Normal(Guid.NewGuid());
        bool Admite(ActorAuditoria actor) => AltaManualTipoDocumento.AdmiteDeclaracion(actor, ambito, nombre, [alias], [detalle]);

        Admite(autor).Should().Be(admisible);
        Admite(ActorAuditoria.SinResolver).Should().BeFalse();
        Admite(autor with { UsuarioSimuladoId = Guid.NewGuid() }).Should().BeFalse();
        Admite(autor with { Via = TipoViaAcceso.SesionPrivilegiada }).Should().BeFalse();
        Admite(autor with { Via = (TipoViaAcceso)999 }).Should().BeFalse();
        Admite(autor with { ActorRealUsuarioId = Guid.Empty }).Should().BeFalse();
    }

    [Fact]
    public void Solo_la_declaracion_explicita_cambia_la_accion_del_alta_y_nunca_rebaja_un_tipo_protegido()
    {
        var ordinario = new TipoDocumento("Permiso", null, false, 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        var alta = (CaeManager.Domain.Auditoria.IAccionAuditoriaAlta)ordinario;
        alta.AccionAuditoriaAlta.Should().BeNull();
        ordinario.RegistrarDeclaracionOrdinariaDeAlta();
        alta.AccionAuditoriaAlta.Should().Be("AltaOrdinaria");
        ordinario.LecturaIaActiva.Should().BeFalse();

        var protegido = new TipoDocumento("Permiso anterior", null, false, 1, AmbitoAplicacion.Empresa);
        Action declarar = protegido.RegistrarDeclaracionOrdinariaDeAlta;
        declarar.Should().Throw<InvalidOperationException>();
        protegido.RevelaSalud.Should().BeTrue();
    }

    private readonly TipoDocumentoRepositorioFalso _repositorio = new();

    [Theory]
    [InlineData("Informe médico")]
    [InlineData("INFORMES MEDICOS")]
    [InlineData("informe_me\u0301dico")]
    [InlineData("Informe mé\u00ADdico")]
    [InlineData("InformeMédico2026")]
    [InlineData("Historia clínica")]
    [InlineData("Analíticas de sangre")]
    [InlineData("Reconocimientos-médicos")]
    [InlineData("Reconocimiento periódico")]
    [InlineData("Diagnóstico")]
    [InlineData("Baja médica")]
    [InlineData("Parte de baja")]
    [InlineData("Parte de IT")]
    [InlineData("Parte de accidente")]
    [InlineData("Informe de investigación de accidente o incidente")]
    [InlineData("Comunicación de accidente de trabajo")]
    [InlineData("Registro de accidentes")]
    [InlineData("Accidente laboral")]
    [InlineData("Historial de lesiones")]
    [InlineData("Informe de lesió")]
    [InlineData("Parte de alta")]
    [InlineData("Parte de confirmación")]
    [InlineData("Parte de baja de la Seguridad Social")]
    [InlineData("Parte de alta de la Seguridad Social")]
    [InlineData("Comunicado de baja a la Seguridad Social")]
    [InlineData("Prevención: parte de accidente")]
    [InlineData("Seguro - informe de accidente")]
    [InlineData("Comunicat d'alta")]
    [InlineData("Comunicat de baixa")]
    [InlineData("Alta médica")]
    [InlineData("Confirmación de incapacidad temporal")]
    [InlineData("Informe de la mutua")]
    [InlineData("Parte de la Mutua de Accidentes")]
    [InlineData("Anàlisi de sang")]
    [InlineData("Psico-técnico")]
    [InlineData("Informe psicológico")]
    [InlineData("Enfermedad profesional")]
    [InlineData("Malaltia professional")]
    [InlineData("Carnet de vacunación")]
    [InlineData("Trabajador especialmente sensible")]
    [InlineData("Vigilancia de la salud")]
    [InlineData("Seguridad y salud: vigilancia de la salud")]
    [InlineData("Apto del trabajador")]
    [InlineData("Certificado de aptitud")]
    [InlineData("Certificat d'aptitud mèdica")]
    [InlineData("Revisió mèdica")]
    [InlineData("Vigilància de la salut")]
    [InlineData("Trabajadora embarazada")]
    [InlineData("Grado de discapacidad")]
    [InlineData("Test de alcohol y drogas")]
    [InlineData(TipoDocumento.NombreCertificadoAptitud)]
    [InlineData("certificado de aptitud medica")]
    // Pegadas a una expresión corriente, o entre sí: la excepción no se lleva lo que sigue.
    [InlineData("Seguro de AccidentesInformeMédico")]
    [InlineData("Seguro de accidentesinformemedico")]
    [InlineData("Productos fitosanitariosanalitica")]
    [InlineData("Mantenimiento higiénico-sanitarioreconocimiento")]
    [InlineData("ParteDeBaja")]
    [InlineData("TrabajadorNoApto")]
    [InlineData("PARTEDEBAJA")]
    [InlineData("partedelabaja")]
    [InlineData("PARTEDEIT")]
    [InlineData("partedealta")]
    [InlineData("NOAPTO")]
    // Siglas con puntos y ela geminada, en sus grafías corrientes.
    [InlineData("Parte de I.T.")]
    [InlineData("Baja por I. T.")]
    [InlineData("Prueba V.I.H.")]
    [InlineData("Test P.C.R")]
    [InlineData("Informe d'al·lèrgies")]
    [InlineData("Informe d'al.lèrgies")]
    [InlineData("Informe d'a\u0140lèrgies")]
    // El parte manda sobre la Seguridad Social, esté o no justo delante.
    [InlineData("Parte de la baja de la Seguridad Social")]
    [InlineData("Parte por baja de la Seguridad Social")]
    [InlineData("Parte laboral de baja de la Seguridad Social")]
    [InlineData("Part de baixa")]
    [InlineData("Part d'alta")]
    [InlineData("Baja por IT")]
    [InlineData("Baixa per IT")]
    [InlineData("Comunicado de alta")]
    [InlineData("TRABAJADORNOAPTO")]
    [InlineData("Test de antígenos")]
    [InlineData("Prova d'antígens")]
    [InlineData("Informe de ECG")]
    // Las excepciones corrientes no tapan otro indicio del mismo nombre.
    [InlineData("Protocolo de actuación en caso de accidente e informe médico")]
    [InlineData("Parte en caso de accidente")]
    [InlineData("Curso de PRL en centros sanitarios y reconocimiento")]
    [InlineData("Informe de centros sanitarios")]
    [InlineData("Parte de baja en la SS")]
    // La sigla no se come la conjunción que la sigue.
    [InlineData("Parte de I.T. y alta")]
    [InlineData("Parte de I. T. y confirmación")]
    [InlineData("Parte de I.T.y alta")]
    [InlineData("Informe de E.C.G. y revisión")]
    [InlineData("Parte de trabajo y parte de baja en la Seguridad Social")]
    [InlineData("Parte y justificante de baja en la Seguridad Social")]
    [InlineData("Parte de alta y baja en la Seguridad Social")]
    [InlineData("Baja por contingencias comunes")]
    [InlineData("Baixa per contingències comunes")]
    public void Un_nombre_con_informacion_medica_da_indicio(string nombre) => IndiciosDeDatoDeSalud.Hay(nombre).Should().BeTrue();

    /// <summary>En prueba propia: xUnit sustituye el carácter inválido si viaja como parámetro.</summary>
    [Fact]
    public void Un_texto_que_no_es_Unicode_valido_protege() => IndiciosDeDatoDeSalud.Hay("Texto roto \uD800").Should().BeTrue();

    [Theory]
    [InlineData("Formación en primeros auxilios")]
    [InlineData("Formación en seguridad y salud")]
    [InlineData("Plan de Seguridad y Salud de la obra")]
    [InlineData("Formació en seguretat i salut")]
    [InlineData("Mediciones higiénicas")]
    [InlineData("Trabajos en baja tensión")]
    [InlineData("Parte de trabajo en baja tensión")]
    [InlineData("Certificado de aptitud profesional (CAP)")]
    [InlineData("Mutua de Accidentes")]
    [InlineData("Certificado de mutua")]
    [InlineData("Seguro de accidentes")]
    [InlineData("Seguro colectivo de accidentes laborales")]
    [InlineData("Assegurança d'accidents")]
    [InlineData("Prevención de accidentes laborales")]
    [InlineData("Alta en la Seguridad Social")]
    [InlineData("Justificante de baja en la Seguridad Social")]
    [InlineData("Altas y bajas en Seguridad Social")]
    [InlineData("Alta en el RETA")]
    [InlineData("Curso de salud laboral")]
    [InlineData("Carné de aplicador de productos fitosanitarios")]
    [InlineData("Mantenimiento higiénico-sanitario")]
    [InlineData("Manteniment higienicosanitari")]
    [InlineData("Informe de trabajadores en alta")]
    [InlineData("Informe de la I.T.V.")]
    [InlineData("Assegurança col·lectiva d'accidents")]
    [InlineData("Parte de trabajo y alta en la Seguridad Social")]
    [InlineData("Comunicado de alta en la Seguridad Social")]
    [InlineData("Entrega del protocolo de actuación en caso de accidente")]
    [InlineData("Protocol d'actuació en cas d'accident")]
    [InlineData("Curso de PRL en centros sanitarios")]
    [InlineData("Justificante de baja en la SS")]
    [InlineData("Informe de vida laboral")]
    [InlineData("Justificante de baja en la S.S. y vida laboral")]
    [InlineData("Justificante de baja en la SS y vida laboral")]
    [InlineData("Parte de trabajo y justificante de baja en la Seguridad Social")]
    [InlineData("Informe de la I.T.C. de alta tensión")]
    [InlineData("Curso de soldadura")]
    [InlineData("")]
    [InlineData(null)]
    public void Un_nombre_corriente_no_da_indicio(string? nombre) => IndiciosDeDatoDeSalud.Hay(nombre).Should().BeFalse();

    [Theory]
    [InlineData("Curso de andamios", null, AmbitoAplicacion.Trabajador, SensibilidadDocumental.DatosPersonales)]
    [InlineData("Curso de andamios", "AND", AmbitoAplicacion.Trabajador, SensibilidadDocumental.DatosPersonales)]
    [InlineData("Analítica", null, AmbitoAplicacion.Trabajador, SensibilidadDocumental.CategoriaEspecialSalud)]
    [InlineData("Documento anual", "Reconocimiento médico", AmbitoAplicacion.Trabajador, SensibilidadDocumental.CategoriaEspecialSalud)]
    [InlineData("Parte de I.T. y alta", null, AmbitoAplicacion.Trabajador, SensibilidadDocumental.CategoriaEspecialSalud)]
    [InlineData("Documento anual", "Informe de E.C.G. y revisión", AmbitoAplicacion.Trabajador, SensibilidadDocumental.CategoriaEspecialSalud)]
    [InlineData("Documento anual", "Justificante de baja en la S.S. y vida laboral", AmbitoAplicacion.Trabajador, SensibilidadDocumental.DatosPersonales)]
    [InlineData(TipoDocumento.NombreCertificadoAptitud, null, AmbitoAplicacion.Trabajador, SensibilidadDocumental.CategoriaEspecialSalud)]
    [InlineData("Curso de andamios", null, AmbitoAplicacion.Empresa, SensibilidadDocumental.CategoriaEspecialSalud)]
    [InlineData("Curso de andamios", null, AmbitoAplicacion.Cliente, SensibilidadDocumental.CategoriaEspecialSalud)]
    public async Task Crear_decide_la_sensibilidad_y_nunca_enciende_la_IA(
        string nombre, string? alias, AmbitoAplicacion ambito, SensibilidadDocumental esperada)
    {
        (await CrearAsync(nombre, alias, ambito)).Should().BeNull();

        var tipo = _repositorio.Tipos.Should().ContainSingle().Subject;
        tipo.Sensibilidad.Should().Be(esperada);
        if (alias is null)
            AltaManualTipoDocumento.NaceriaProtegidoSinAlias(nombre, ambito).Should().Be(tipo.RevelaSalud,
                "el aviso de alta sin alias debe anticipar la protección del tipo que se guarda");
        (tipo.LecturaIaActiva, tipo.VerificacionIaActiva, tipo.DeteccionTrabajadoresActiva).Should().Be((false, false, false));
        tipo.SoloConclusionAptitud.Should().BeFalse("un tipo hecho a mano no es el certificado inicial, se llame como se llame");
    }

    [Theory]
    [InlineData("Analítica", null)]
    [InlineData(TipoDocumento.NombreCertificadoAptitud, null)]
    [InlineData("Curso de andamios", "Parte de baja")]
    [InlineData("Informe de E.C.G. y revisión", null)]
    [InlineData("Curso de andamios", "Parte de I. T. y confirmación")]
    public async Task Editar_con_un_nombre_o_un_alias_medico_protege_y_apaga_la_IA(string nombre, string? alias)
    {
        var tipo = Corriente();

        (await EditarAsync(tipo, nombre, alias)).Should().BeNull();

        tipo.RevelaSalud.Should().BeTrue();
        (tipo.LecturaIaActiva, tipo.VerificacionIaActiva, tipo.DeteccionTrabajadoresActiva).Should().Be((false, false, false));
        tipo.SoloConclusionAptitud.Should().BeFalse();
    }

    [Fact]
    public async Task Quitar_el_alias_o_renombrar_no_retira_la_proteccion()
    {
        var tipo = Corriente();
        (await EditarAsync(tipo, "Curso de andamios", "Informe médico")).Should().BeNull();

        (await EditarAsync(tipo, "Curso de andamios", null)).Should().BeNull();
        tipo.Aliases.Should().BeEmpty("control: la edición se ha guardado");
        tipo.RevelaSalud.Should().BeTrue("quitar el alias no dice qué documentos hay ya archivados");
        (await EditarAsync(tipo, "Curso de encofrado", null)).Should().BeNull();
        tipo.Nombre.Should().Be("Curso de encofrado");
        tipo.RevelaSalud.Should().BeTrue();
    }

    [Fact]
    public async Task Guardar_otro_campo_no_reclasifica_un_tipo_que_ya_tenia_ese_nombre_y_ese_alias()
    {
        var tipo = Corriente("Parte de accidente", "Baja médica");

        (await EditarAsync(tipo, " Parte de accidente ", "baja médica")).Should().BeNull();

        tipo.Orden.Should().Be(OrdenEditado, "control: la edición se ha guardado");
        tipo.Sensibilidad.Should().Be(SensibilidadDocumental.DatosPersonales, "los tipos existentes no cambian");
        tipo.LecturaIaActiva.Should().BeTrue();
    }

    [Theory]
    [InlineData("Curso de andamios", "Baja médica", "Baja médica", null)]
    [InlineData("Curso de andamios", "Baja médica", "Baja médica", "Curso de andamios")]
    [InlineData("Parte de accidente", null, "Curso de andamios", "Parte de accidente")]
    public async Task Pasar_un_texto_medico_antiguo_de_alias_a_nombre_o_al_reves_protege(
        string nombre, string? alias, string nuevoNombre, string? nuevoAlias)
    {
        // Mutante: comparar los dos campos con un solo conjunto de textos anteriores.
        var tipo = Corriente(nombre, alias);

        (await EditarAsync(tipo, nuevoNombre, nuevoAlias)).Should().BeNull();

        tipo.RevelaSalud.Should().BeTrue();
        tipo.LecturaIaActiva.Should().BeFalse();
    }

    [Theory]
    [InlineData("INFORMEVIH", null, "InformeVIH", null)]
    [InlineData("Curso de andamios", "INFORMEVIH", "Curso de andamios", "InformeVIH")]
    public async Task Cambiar_solo_las_mayusculas_protege_si_el_texto_empieza_a_dar_indicio(
        string nombre, string? alias, string nuevoNombre, string? nuevoAlias)
    {
        // Mutante: dar por igual todo texto que solo cambia de mayúsculas.
        IndiciosDeDatoDeSalud.Hay("INFORMEVIH").Should().BeFalse("control: todo en mayúsculas no se separa");
        var tipo = Corriente(nombre, alias);

        (await EditarAsync(tipo, nuevoNombre, nuevoAlias)).Should().BeNull();

        tipo.RevelaSalud.Should().BeTrue();
        tipo.LecturaIaActiva.Should().BeFalse();
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador)]
    [InlineData(AmbitoAplicacion.Empresa)]
    public async Task Si_el_rol_se_revoca_durante_el_alta_no_se_crea_nada(AmbitoAplicacion ambito)
    {
        // Mutantes: comprobar el rol solo al empezar, o volver a hacerlo con el alcance memoizado.
        var usuario = new UsuarioConRol { Rol = "Administrador" };
        var invalidador = new InvalidadorQueDescubre(() => usuario.Rol = null);

        (await CrearAsync("Curso de andamios", null, ambito, usuario, invalidador)).Should().Be("TipoDocumento.SoloAdministrador");

        invalidador.Llamadas.Should().Be(1, "control: ha pasado la primera comprobación con el rol en vigor");
        _repositorio.Tipos.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_rol_se_revoca_durante_la_ultima_consulta_ni_el_alta_ni_la_edicion_guardan()
    {
        // Sin Centros solicitados, la consulta de los que se gestionan no rechaza nada por sí sola. Mutante, en cada comando:
        // comprobar el rol antes de ella, o después sin descartar el alcance memoizado.
        var (usuario, alcance, invalidador) = RevocadoDuranteLaConsulta();
        (await CrearAsync("Curso de andamios", null, AmbitoAplicacion.Trabajador, usuario, invalidador, alcance))
            .Should().Be("TipoDocumento.SoloAdministrador");
        _repositorio.Tipos.Should().BeEmpty();
        alcance.Consultas.Should().Be(1, "control: ha llegado a la consulta con el rol en vigor");

        var tipo = Corriente();
        var guardado = new UnitOfWorkFalso();
        (usuario, alcance, invalidador) = RevocadoDuranteLaConsulta();
        (await EditarAsync(tipo, "Otro nombre", null, usuario, new(), invalidador, alcance, guardado))
            .Should().Be("TipoDocumento.SoloAdministrador");
        guardado.VecesGuardado.Should().Be(0);
        alcance.Consultas.Should().Be(1, "control: ha llegado a la consulta con el rol en vigor");
    }

    private static (UsuarioConRol, AlcanceQueAvisa, InvalidadorQueDescubre) RevocadoDuranteLaConsulta()
    {
        var usuario = new UsuarioConRol { Rol = "Administrador" };
        var alcance = new AlcanceQueAvisa();
        return (usuario, alcance, new InvalidadorQueDescubre(() => usuario.Rol = alcance.Consultas > 0 ? null : usuario.Rol));
    }

    private sealed class AlcanceQueAvisa : AlcanceDatosServiceFalso, IAlcanceDatosService
    {
        public int Consultas { get; private set; }

        Task<IReadOnlyList<Guid>?> IAlcanceDatosService.ObtenerCentroIdsParaGestionAsync(CancellationToken cancellationToken)
        {
            Consultas++;
            return Task.FromResult<IReadOnlyList<Guid>?>([]);
        }
    }

    /// <summary>La revocación ya confirmada que el alcance memoizado aún no enseña.</summary>
    private sealed class InvalidadorQueDescubre(Action revocacion) : IInvalidadorAlcance
    {
        public int Llamadas { get; private set; }

        public void Invalidar()
        {
            Llamadas++;
            revocacion();
        }
    }

    [Fact]
    public async Task Si_el_rol_se_revoca_mientras_espera_el_candado_no_se_guarda_nada()
    {
        // Mutante: comprobar el rol solo antes de esperar.
        var tipo = Corriente();
        var usuario = new UsuarioConRol { Rol = "Administrador" };
        var candado = new SerializacionAltasAcreditacionEmpresaFalsa { AlTomarElCandado = () => usuario.Rol = null };

        (await EditarAsync(tipo, "Otro nombre", "Otro alias", usuario, candado)).Should().Be("TipoDocumento.SoloAdministrador");

        candado.Llamadas.Should().Be(1, "control: ha llegado al candado con el rol en vigor");
        tipo.Nombre.Should().Be("Curso de andamios");
        tipo.Aliases.Should().BeEmpty();
    }

    private sealed class UsuarioConRol : ICurrentUserService
    {
        public string? Rol { get; set; }
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(null);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(Rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(null);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    [Fact]
    public async Task Editar_un_tipo_que_ya_era_de_salud_respeta_la_IA_que_encendio_su_Administrador()
    {
        var tipo = new TipoDocumento("Aptitud", null, false, 1, AmbitoAplicacion.Trabajador);
        tipo.EstablecerLecturaIaActiva(true);
        _repositorio.Agregar(tipo);

        (await EditarAsync(tipo, "Informe médico", null)).Should().BeNull();

        tipo.Nombre.Should().Be("Informe médico");
        tipo.LecturaIaActiva.Should().BeTrue("el Tenant propietario la enciende por tipo (DPA 16.4)");
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Sin_ser_Administrador_el_servidor_rechaza_crear_y_editar(string? rol)
    {
        (await CrearAsync("Curso de andamios", null, AmbitoAplicacion.Trabajador, rol)).Should().Be("TipoDocumento.SoloAdministrador");
        _repositorio.Tipos.Should().BeEmpty();

        var tipo = Corriente();
        (await EditarAsync(tipo, "Otro nombre", null, rol)).Should().Be("TipoDocumento.SoloAdministrador");
        tipo.Nombre.Should().Be("Curso de andamios");
    }

    private TipoDocumento Corriente(string nombre = "Curso de andamios", string? alias = null)
    {
        var tipo = new TipoDocumento(nombre, null, false, 1, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerAliases(alias is null ? [] : [alias]);
        tipo.EstablecerVerificacionIaActiva(true);
        tipo.EstablecerDeteccionTrabajadoresActiva(true);
        _repositorio.Agregar(tipo);
        return tipo;
    }

    private const int OrdenEditado = 7;

    private Task<string?> CrearAsync(string nombre, string? alias, AmbitoAplicacion ambito, string? rol = "Administrador") =>
        CrearAsync(nombre, alias, ambito, new UsuarioConRol { Rol = rol }, new InvalidadorAlcanceInerte());

    private async Task<string?> CrearAsync(
        string nombre, string? alias, AmbitoAplicacion ambito, ICurrentUserService usuario, IInvalidadorAlcance invalidador,
        IAlcanceDatosService? alcance = null)
    {
        var resultado = await new CrearTipoDocumentoCommandHandler(
                _repositorio, new TipoDocumentoCentroRepositorioFalso(), new CentrosQueryContextFalso(),
                alcance ?? new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), usuario, invalidador)
            .Handle(new(nombre, null, false, 1, ambito, RequisitoDocumental.No, NaturalezaJuridica.RequisitoCliente,
                null, null, null, null, null, [], alias is null ? null : [alias]), CancellationToken.None);
        return resultado.EsFallido ? resultado.Error.Codigo : null;
    }

    private Task<string?> EditarAsync(TipoDocumento tipo, string nombre, string? alias, string? rol = "Administrador") =>
        EditarAsync(tipo, nombre, alias, new UsuarioConRol { Rol = rol }, new SerializacionAltasAcreditacionEmpresaFalsa());

    private async Task<string?> EditarAsync(
        TipoDocumento tipo, string nombre, string? alias, ICurrentUserService usuario, SerializacionAltasAcreditacionEmpresaFalsa candado,
        IInvalidadorAlcance? invalidador = null, IAlcanceDatosService? alcance = null, UnitOfWorkFalso? guardado = null)
    {
        var resultado = await new EditarTipoDocumentoCommandHandler(
                _repositorio, new TipoDocumentoCentroRepositorioFalso(), new CentrosQueryContextFalso(),
                new AltaAcreditacionesPlataformaServiceFalso(), alcance ?? new AlcanceDatosServiceFalso(), guardado ?? new UnitOfWorkFalso(),
                candado, usuario, invalidador)
            .Handle(new(tipo.Id, nombre, null, false, OrdenEditado, RequisitoDocumental.No, NaturalezaJuridica.RequisitoCliente,
                null, null, null, null, null, [], alias is null ? null : [alias]), CancellationToken.None);
        return resultado.EsFallido ? resultado.Error.Codigo : null;
    }
}
