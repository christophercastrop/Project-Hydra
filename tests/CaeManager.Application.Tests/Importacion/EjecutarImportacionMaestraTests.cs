using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Domain.Common;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionMaestra;
using CaeManager.Application.Importacion.Maestra;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;
using ClientesFalsos = CaeManager.Application.Tests.Clientes;
using DocumentosFalsos = CaeManager.Application.Tests.Documentos;
using PlantillasFalsas = CaeManager.Application.Tests.Plantillas;

namespace CaeManager.Application.Tests.Importacion;

/// <summary>
/// Paso 1 del Importador (plantilla maestra): modos Completar vacíos / Reemplazar, aviso N14 (nº de campos y valores
/// previos), vista previa sin escribir e idempotencia. Arnés en memoria; la carrera concurrente real vive en IntegrationTests.
/// </summary>
public class EjecutarImportacionMaestraTests
{
    private const string CifGestionada = "B12345674";
    private const string CifCliente = "A58818501";
    private const string Dni = "12345678Z";

    private sealed class Escenario(bool administrador = true)
    {
        public ClientesFalsos.EmpresaRepositorioFalso EmpresaRepositorio { get; } = new();
        public OperacionImportacionRepositorioFalso Operaciones { get; } = new();
        public CaeManager.Application.Tests.Trabajadores.TrabajadorRepositorioFalso TrabajadorRepositorio { get; } = new();
        public CaeManager.Application.Tests.Centros.CentroRepositorioFalso CentroRepositorio { get; } = new();
        public PlantillasFalsas.CentrosQueryContextFalso Centros { get; } = new();
        public DocumentosFalsos.EmpresasQueryContextFalso Empresas { get; } = new();
        public PlantillasFalsas.TrabajadoresQueryContextFalso Trabajadores { get; } = new();
        public EscenarioImportacionCombinada.RelacionesRegistradas Relaciones { get; } = new() { Permitir = true };

        public AltaAcreditacionesPlataformaServiceFalso Altas { get; } = new();
        public CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa Serializacion { get; } = new();
        public HistorialImportacionRepositorioFalso Historial { get; } = new();
        public Guid UsuarioId { get; } = Guid.NewGuid();
        public ILimiteEmpresaPropia? Limite { get; set; }
        public const string NombreArchivo = "maestra.xlsx";

        /// <summary>Catálogo de tipos de documento y requisitos por Centro: los que recibe un Centro nuevo.</summary>
        public CaeManager.Application.Tests.TiposDocumento.TiposDocumentoQueryContextFalso TiposDocumento { get; } = new();
        public CaeManager.Application.Tests.TiposDocumento.TipoDocumentoCentroRepositorioFalso RequisitosDeCentro { get; } = new();

        public EjecutarImportacionMaestraCommandHandler Handler()
        {
            // El arnés siembra Empresas y Trabajadores en los contextos de consulta falsos; el handler los lee releídos
            // por los repositorios.
            EmpresaRepositorio.Existentes = () => Empresas.ListaEmpresas;
            TrabajadorRepositorio.Existentes = () => Trabajadores.ListaTrabajadores;
            return new(
                EmpresaRepositorio, Relaciones, CentroRepositorio, TrabajadorRepositorio, Centros, Empresas,
                Operaciones, new Autorizacion(administrador), Altas, Serializacion, Historial, new Usuario(UsuarioId),
                Limite ?? CaeManager.Application.Tests.Empresas.LimitesDePrueba.SinEmpresaPropia(),
                new CaeManager.Application.Centros.RequisitosMinimosDeCentro(TiposDocumento, RequisitosDeCentro));
        }

        /// <summary>Como la pantalla: confirma con la huella de una vista previa del mismo plan y modo calculada justo antes.</summary>
        public async Task<Result<ResultadoImportacionMaestraDto>> EjecutarAsync(PlanImportacionMaestraDto plan, bool reemplazar = false)
        {
            var previa = await PrevisualizarAsync(plan, reemplazar);
            return await ConfirmarAsync(plan, reemplazar, previa.EsExitoso ? previa.Valor.CalcularHuella() : string.Empty);
        }

        public async Task<Result<ResultadoImportacionMaestraDto>> ConfirmarAsync(PlanImportacionMaestraDto plan, bool reemplazar, string huella) =>
            await Handler().Handle(new EjecutarImportacionMaestraCommand(plan, reemplazar, huella, NombreArchivo), CancellationToken.None);

        public async Task<Result<ResultadoImportacionMaestraDto>> PrevisualizarAsync(PlanImportacionMaestraDto plan, bool reemplazar = false) =>
            await Handler().Handle(new PrevisualizarImportacionMaestraCommand(plan, reemplazar), CancellationToken.None);

        private sealed class Autorizacion(bool administrador) : IAutorizacionEscrituraEfectiva
        {
            public Task<bool> EsActoDeAdministradorAsync(CancellationToken cancellationToken = default) => Task.FromResult(administrador);

            public Task<AutoridadCargaMasiva> ObtenerAutoridadCargaMasivaAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(administrador ? AutoridadCargaMasiva.Total : AutoridadCargaMasiva.Ninguna);
        }

        private sealed class Usuario(Guid usuarioId) : ICurrentUserService
        {
            public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(usuarioId);
            public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(null);
            public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(null);
            public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(null);
            public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(false);
        }
    }

    private static PlanImportacionMaestraDto Plan(
        IReadOnlyList<EmpresaMaestraDto>? empresas = null, IReadOnlyList<ClienteEmpresarialMaestraDto>? clientes = null,
        IReadOnlyList<CentroMaestraDto>? centros = null, IReadOnlyList<TrabajadorMaestraDto>? trabajadores = null,
        Guid? operacionId = null) =>
        new(operacionId ?? Guid.NewGuid(), empresas ?? [], clientes ?? [], centros ?? [], trabajadores ?? [], [], [], []);

    private static EmpresaMaestraDto FilaEmpresa(string? cnae = "4321", string? convenio = "Convenio nuevo", int fila = 3) =>
        new(fila, "Industrias Ficticias, S.L.", CifGestionada, cnae, convenio, null, YaExiste: false);

    private static CentroMaestraDto FilaCentro(string? contacto = "Persona Ficticia Cinco", int fila = 3) =>
        new(fila, "Planta Norte", CifCliente, CifGestionada, "PN-01", "Calle Ficticia 1, 28000 Ciudad", contacto, null, false, YaExiste: false);

    private static TrabajadorMaestraDto FilaTrabajador(string nombre = "Nombre Ficticio", string? correo = "trabajador@ejemplo.invalid", int fila = 3) =>
        new(fila, nombre, "Apellido Ejemplo", Dni, CifGestionada, "Apellido Ejemplo Nombre", "Oficial 1ª",
            new DateOnly(1985, 6, 15), correo, null, null, TipoContratacion.CuentaAjena, YaExiste: false);

    private static ClienteEmpresarialMaestraDto FilaCliente() =>
        new(3, "Distribuciones Ficticias, S.A.", CifCliente, EsCritico: false, CifGestionada, null, YaExiste: false, Cnae: "43.21", OrganizacionSpa: "No tiene SPA");

    private static Empresa GestionadaExistente(string? convenio = "Convenio previo") =>
        new("Industrias Ficticias, S.L.", CifGestionada, cnae: null, convenioAplicable: convenio);

    [Fact]
    public async Task Al_confirmar_se_revalida_el_alta_aunque_el_plan_haya_pasado_la_vista_previa()
    {
        var e = new Escenario();
        var plan = Plan([FilaEmpresa()], [FilaCliente() with { Cnae = "99.999" }]);
        var informe = (await e.EjecutarAsync(plan)).Valor;

        informe.ClientesCreados.Should().Be(0);
        informe.RelacionesCreadas.Should().Be(0);
        informe.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("CNAE");
        e.EmpresaRepositorio.Empresas.Should().NotContain(x => x.Cif == CifCliente);
    }

    [Fact]
    public async Task Un_plan_nuevo_crea_Empresa_Cliente_empresarial_relacion_Centro_y_Trabajador()
    {
        var e = new Escenario();
        var plan = Plan([FilaEmpresa()], [FilaCliente()], [FilaCentro()], [FilaTrabajador()]);

        var r = (await e.EjecutarAsync(plan)).Valor;

        r.EmpresasCreadas.Should().Be(1);
        r.ClientesCreados.Should().Be(1);
        var contraparte = e.EmpresaRepositorio.Empresas.Single(x => x.Cif == CifCliente);
        contraparte.Cnae.Should().Be("43.21");
        contraparte.OrganizacionSpa.Should().Be("No tiene SPA");
        r.RelacionesCreadas.Should().Be(1);
        r.CentrosCreados.Should().Be(1);
        r.TrabajadoresCreados.Should().Be(1);
        r.Omitidos.Should().BeEmpty();
        e.Relaciones.Agregadas.Should().ContainSingle();
        e.CentroRepositorio.Centros.Should().ContainSingle().Which.Direccion.Should().Be("Calle Ficticia 1, 28000 Ciudad");
        e.CentroRepositorio.Centros.Single().ViaAlta.Should().Be(ViaAltaCentro.Outbound);
        e.TrabajadorRepositorio.Trabajadores.Should().ContainSingle().Which.Puesto.Should().Be("Oficial 1ª");
    }

    [Fact]
    public async Task Un_Centro_nuevo_nace_con_los_requisitos_minimos_y_la_vista_previa_no_los_escribe()
    {
        var e = new Escenario();
        var minimos = RequisitosMinimosDeCentroImportadoTests.SembrarCatalogo(e.TiposDocumento.ListaTiposDocumento);
        var plan = Plan([FilaEmpresa()], [FilaCliente()], [FilaCentro()]);

        await e.PrevisualizarAsync(plan);
        e.RequisitosDeCentro.Relaciones.Should().BeEmpty();
        await e.EjecutarAsync(plan);

        var centro = e.CentroRepositorio.Centros.Should().ContainSingle().Subject;
        e.RequisitosDeCentro.Relaciones.Select(r => (r.CentroId, r.TipoDocumentoId)).Should().BeEquivalentTo(minimos.Select(t => (centro.Id, t)));
    }

    [Theory]
    [InlineData(TipoContratacion.CuentaAjena)]
    [InlineData(TipoContratacion.Autonomo)]
    [InlineData(TipoContratacion.Voluntario)]
    [InlineData(TipoContratacion.Extranjero)]
    public async Task Un_Trabajador_nuevo_se_guarda_con_el_tipo_de_contratacion_del_archivo(TipoContratacion tipo)
    {
        var e = new Escenario();

        await e.EjecutarAsync(Plan([FilaEmpresa()], trabajadores: [FilaTrabajador() with { TipoContratacion = tipo }]));

        e.TrabajadorRepositorio.Trabajadores.Should().ContainSingle().Which.TipoContratacion.Should().Be(tipo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_tipo_de_contratacion_de_un_Trabajador_existente_solo_cambia_con_Reemplazar_y_queda_el_previo(bool reemplazar)
    {
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var existente = Trabajador.DeEmpresa(gestionada.Id, "Nombre Ficticio", "Apellido Ejemplo", Dni, new DateOnly(1985, 6, 15),
            "trabajador@ejemplo.invalid", null, null, null, "Oficial 1ª");
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Trabajadores.ListaTrabajadores.Add(existente);

        var r = (await e.EjecutarAsync(
            Plan(trabajadores: [FilaTrabajador() with { TipoContratacion = TipoContratacion.Autonomo, YaExiste = true }]), reemplazar)).Valor;

        existente.TipoContratacion.Should().Be(reemplazar ? TipoContratacion.Autonomo : TipoContratacion.CuentaAjena);
        r.TrabajadoresActualizados.Should().Be(reemplazar ? 1 : 0);
        r.Advertencias.Select(a => (a.Hoja, a.Fila)).Should().Equal(reemplazar ? [] : [("Trabajadores", 3)]);
        r.ValoresSobrescritos.Should().BeEquivalentTo(reemplazar
            ? [new ValorPrevioDto("Trabajadores", 3, "Tipo de contratación", "Cuenta ajena", "Autónomo")]
            : Array.Empty<ValorPrevioDto>());
    }

    [Fact]
    public async Task Completar_vacios_rellena_lo_vacio_y_nunca_sobrescribe_un_dato_presente()
    {
        var e = new Escenario();
        var existente = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(existente);

        var r = (await e.EjecutarAsync(Plan([FilaEmpresa() with { YaExiste = true }]), reemplazar: false)).Valor;

        r.EmpresasActualizadas.Should().Be(1);
        existente.Cnae.Should().Be("4321", "estaba vacío");
        existente.ConvenioAplicable.Should().Be("Convenio previo", "tenía valor: Completar no lo toca");
        r.CamposRellenados.Should().Be(1);
        r.ValoresSobrescritos.Should().BeEmpty();
    }

    [Fact]
    public async Task Reemplazar_sobrescribe_y_devuelve_la_lista_de_valores_previos_con_hoja_fila_y_campo()
    {
        var e = new Escenario();
        var existente = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(existente);

        var r = (await e.EjecutarAsync(Plan([FilaEmpresa(fila: 7) with { YaExiste = true }]), reemplazar: true)).Valor;

        existente.ConvenioAplicable.Should().Be("Convenio nuevo");
        existente.Cnae.Should().Be("4321");
        r.CamposRellenados.Should().Be(1);
        r.ValoresSobrescritos.Should().ContainSingle().Which.Should().Be(
            new ValorPrevioDto("Empresas", 7, "Convenio aplicable", "Convenio previo", "Convenio nuevo"));
    }

    [Fact]
    public async Task Una_celda_vacia_del_archivo_nunca_borra_un_dato_ni_siquiera_en_Reemplazar()
    {
        var e = new Escenario();
        var existente = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(existente);

        var r = (await e.EjecutarAsync(Plan([FilaEmpresa(cnae: null, convenio: null) with { YaExiste = true }]), reemplazar: true)).Valor;

        existente.ConvenioAplicable.Should().Be("Convenio previo");
        r.EmpresasActualizadas.Should().Be(0);
        r.ValoresSobrescritos.Should().BeEmpty();
    }

    [Fact]
    public async Task Reemplazar_en_un_Trabajador_existente_lista_el_correo_previo_como_valor_sobrescrito()
    {
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(gestionada);
        var trabajador = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(
            gestionada.Id, "Nombre Ficticio", "Apellido Ejemplo", Dni, new DateOnly(1985, 6, 15), "previo@ejemplo.invalid");
        e.Trabajadores.ListaTrabajadores.Add(trabajador);

        var r = (await e.EjecutarAsync(
            Plan(trabajadores: [FilaTrabajador(correo: "nuevo@ejemplo.invalid", fila: 9) with { YaExiste = true }]), reemplazar: true)).Valor;

        trabajador.Email.Should().Be("nuevo@ejemplo.invalid");
        r.TrabajadoresActualizados.Should().Be(1);
        r.ValoresSobrescritos.Should().Contain(v => v.Hoja == "Trabajadores" && v.Fila == 9 && v.Campo == "Correo" && v.ValorPrevio == "previo@ejemplo.invalid");
    }

    [Fact]
    public async Task La_vista_previa_no_escribe_nada_y_cuenta_lo_mismo_que_confirmar()
    {
        var e = new Escenario();
        var existente = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(existente);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }], clientes: [FilaCliente()]);

        var previa = (await e.PrevisualizarAsync(plan, reemplazar: true)).Valor;

        existente.ConvenioAplicable.Should().Be("Convenio previo", "la vista previa no muta nada");
        e.EmpresaRepositorio.Empresas.Should().BeEmpty();
        e.Relaciones.Agregadas.Should().BeEmpty();
        (await e.Operaciones.ExisteAsync(plan.OperacionId)).Should().BeFalse("la vista previa no consume la operación");

        var real = (await e.EjecutarAsync(plan, reemplazar: true)).Valor;
        real.Should().BeEquivalentTo(previa, "N14: el aviso previo debe coincidir con lo que se hace al confirmar");
    }

    [Fact]
    public async Task Si_otro_rellena_un_campo_entre_la_vista_previa_y_confirmar_en_Reemplazar_no_se_sobrescribe_sin_mostrarlo()
    {
        // Revisión Codex de la PR #2164, r1, MEDIO 1: la vista previa mostró el CNAE vacío (se rellenaría, sin valor previo
        // que avisar); otro Administrador del Tenant lo rellena antes de confirmar. Confirmar no puede sobrescribirlo.
        var e = new Escenario();
        var existente = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(existente);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }]);
        var previa = (await e.PrevisualizarAsync(plan, reemplazar: true)).Valor;
        previa.ValoresSobrescritos.Should().NotContain(v => v.Campo == "CNAE");

        existente.Actualizar(existente.RazonSocial, existente.Cif, "9999", existente.ConvenioAplicable, existente.EsActividadAnexoI);
        var r = await e.ConfirmarAsync(plan, reemplazar: true, previa.CalcularHuella());

        r.Error.Should().Be(ErroresImportacionMaestra.VistaPreviaCambiada);
        existente.Cnae.Should().Be("9999", "el valor que la vista previa no mostró no se sobrescribe");
        existente.ConvenioAplicable.Should().Be("Convenio previo", "no se escribe nada de la fila");
        (await e.Operaciones.ExisteAsync(plan.OperacionId)).Should().BeFalse("se puede confirmar tras revisar la vista previa");

        // La vista previa nueva sí lo muestra, y con su huella se escribe.
        var revisada = (await e.PrevisualizarAsync(plan, reemplazar: true)).Valor;
        revisada.ValoresSobrescritos.Should().Contain(new ValorPrevioDto("Empresas", 3, "CNAE", "9999", "4321"));
        (await e.ConfirmarAsync(plan, reemplazar: true, revisada.CalcularHuella())).EsExitoso.Should().BeTrue();
        existente.Cnae.Should().Be("4321");
    }

    [Fact]
    public async Task La_vista_previa_identifica_con_su_motivo_cada_fila_que_la_escritura_omitira_por_una_razon_social_ocupada()
    {
        // Revisión Codex de la PR #2164, r1, MEDIO 2, en la capa que lo garantiza: la vista previa corre la MISMA pasada
        // que la escritura (ProcesarAsync), así que la omisión por razón social ocupada, y la del Trabajador que depende
        // de esa Empresa, se ven con hoja, fila y motivo antes de confirmar. La prueba bUnit lo comprueba con un mediador
        // simulado; esta, con el handler real.
        var e = new Escenario();
        var otra = new Empresa("Industrias Ficticias, S.L.", CifCliente, cnae: null, convenioAplicable: null);
        e.EmpresaRepositorio.Empresas.Add(otra);
        e.Empresas.ListaEmpresas.Add(otra);
        var plan = Plan([FilaEmpresa(fila: 4)], trabajadores: [FilaTrabajador(fila: 6)]);
        var motivoRazonSocial = DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: false).Mensaje;

        var previa = (await e.PrevisualizarAsync(plan)).Valor;

        previa.EmpresasCreadas.Should().Be(0);
        previa.TrabajadoresCreados.Should().Be(0);
        previa.Omitidos.Should().BeEquivalentTo(
            [
                new ItemImportacionDto("Empresas", 4, "Industrias Ficticias, S.L.", motivoRazonSocial),
                new ItemImportacionDto("Trabajadores", 6, "Nombre Ficticio Apellido Ejemplo",
                    $"No se pudo crear o encontrar la Empresa gestionada con CIF \"{CifGestionada}\".")
            ], o => o.WithStrictOrdering());

        var confirmado = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        confirmado.EsExitoso.Should().BeTrue();
        confirmado.Valor.Omitidos.Should().BeEquivalentTo(previa.Omitidos, o => o.WithStrictOrdering(),
            "la escritura omite exactamente las filas, y por los motivos, que mostró la vista previa");
        // Estado final; lo que distingue el comportamiento es la igualdad estricta de Omitidos y las cifras a cero de
        // arriba (que la vista previa no escribe lo prueba La_vista_previa_no_escribe_nada_y_cuenta_lo_mismo_que_confirmar).
        e.EmpresaRepositorio.Empresas.Should().ContainSingle("estado final: solo la Empresa que ya ocupaba la razón social").Which.Should().BeSameAs(otra);
        e.TrabajadorRepositorio.Trabajadores.Should().BeEmpty("estado final: el Trabajador omitido no se da de alta");
    }

    [Fact]
    public async Task En_Completar_un_cambio_entre_la_vista_previa_y_confirmar_tambien_pide_revisarla()
    {
        // Completar nunca sobrescribe, pero lo escrito tampoco sería lo mostrado (un campo «se rellenará» ya no).
        var e = new Escenario();
        var existente = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(existente);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        previa.CamposRellenados.Should().Be(1);

        existente.Actualizar(existente.RazonSocial, existente.Cif, "9999", existente.ConvenioAplicable, existente.EsActividadAnexoI);
        var r = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        r.Error.Should().Be(ErroresImportacionMaestra.VistaPreviaCambiada);
        existente.Cnae.Should().Be("9999");
    }

    [Fact]
    public async Task Cambios_compensados_entre_la_vista_previa_y_confirmar_tambien_piden_revisarla()
    {
        // Revisión Codex de la PR #2164, r2, MEDIO 1: la vista previa iba a rellenar el CNAE de la Empresa A y no el de la
        // B. Otro Administrador del Tenant rellena el de A y vacía el de B antes de confirmar. Las cifras no cambian (una
        // Empresa actualizada, un campo rellenado), pero lo que se escribiría es otro campo de otra Empresa.
        const string cifB = "A28017895";
        var e = new Escenario();
        var a = GestionadaExistente();
        var b = new Empresa("Montajes Ficticios, S.L.", cifB, cnae: "1111", convenioAplicable: "Convenio previo");
        e.Empresas.ListaEmpresas.Add(a);
        e.Empresas.ListaEmpresas.Add(b);
        var plan = Plan([
            FilaEmpresa() with { YaExiste = true },
            new EmpresaMaestraDto(4, "Montajes Ficticios, S.L.", cifB, "4321", "Convenio nuevo", null, YaExiste: true)]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        previa.EmpresasActualizadas.Should().Be(1);
        previa.CamposRellenados.Should().Be(1);
        previa.DetalleCamposRellenados.Should().Equal(new CampoRellenadoDto("Empresas", 3, "CNAE", "4321"));

        a.Actualizar(a.RazonSocial, a.Cif, "9999", a.ConvenioAplicable, a.EsActividadAnexoI);
        b.Actualizar(b.RazonSocial, b.Cif, null, b.ConvenioAplicable, b.EsActividadAnexoI);
        var compensada = (await e.PrevisualizarAsync(plan)).Valor;
        compensada.EmpresasActualizadas.Should().Be(1, "las cifras de la vista previa no cambian");
        compensada.CamposRellenados.Should().Be(1);

        var r = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        r.Error.Should().Be(ErroresImportacionMaestra.VistaPreviaCambiada);
        b.Cnae.Should().BeNull("no se rellena un campo que la vista previa no mostró");
        a.Cnae.Should().Be("9999");
        (await e.Operaciones.ExisteAsync(plan.OperacionId)).Should().BeFalse();
    }

    [Fact]
    public async Task Un_cambio_entre_la_comprobacion_y_la_escritura_descarta_lo_pendiente_y_no_guarda()
    {
        // La escritura compara su propio resultado antes de guardar: cubre el hueco entre la comprobación y su lectura.
        var e = new Escenario();
        var existente = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(existente);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }], clientes: [FilaCliente()]);
        var previa = (await e.PrevisualizarAsync(plan, reemplazar: true)).Valor;
        var lecturas = 0;
        // Lecturas: la comprobación (1) y la escritura (2). El cambio llega justo antes de la segunda.
        e.EmpresaRepositorio.CambioEnLaBase = emp =>
        {
            if (emp.Id == existente.Id && ++lecturas == 2)
                emp.Actualizar(emp.RazonSocial, emp.Cif, "9999", emp.ConvenioAplicable, emp.EsActividadAnexoI);
        };

        var r = await e.ConfirmarAsync(plan, reemplazar: true, previa.CalcularHuella());

        r.Error.Should().Be(ErroresImportacionMaestra.VistaPreviaCambiada);
        lecturas.Should().Be(2);
        e.Operaciones.VecesDescartado.Should().BeGreaterThan(0, "lo que la escritura dejó pendiente no llega a ningún guardado posterior");
        (await e.Operaciones.ExisteAsync(plan.OperacionId)).Should().BeFalse();
    }

    [Fact]
    public void La_huella_distingue_cada_valor_previo_y_cada_motivo_de_omision()
    {
        var baseR = new ResultadoImportacionMaestraDto(0, 1, 0, 0, 0, 0, 0, 0, 0, 1,
            [new ValorPrevioDto("Empresas", 3, "CNAE", "ab", "c")], [], [new ItemImportacionDto("Empresas", 4, "X", "Motivo")]);

        baseR.CalcularHuella().Should().Be((baseR with { }).CalcularHuella());
        baseR.CalcularHuella().Should().NotBe((baseR with { ValoresSobrescritos = [new ValorPrevioDto("Empresas", 3, "CNAE", "a", "bc")] }).CalcularHuella());
        baseR.CalcularHuella().Should().NotBe((baseR with { Omitidos = [new ItemImportacionDto("Empresas", 4, "X", "Otro motivo")] }).CalcularHuella());
        baseR.CalcularHuella().Should().NotBe((baseR with { CamposRellenados = 2 }).CalcularHuella());
        baseR.CalcularHuella().Should().NotBe((baseR with { Omitidos = [], Advertencias = [new ItemImportacionDto("Empresas", 4, "X", "Motivo")] }).CalcularHuella());

        var conAlta = baseR with { DetalleEscrituras = [new EscrituraImportacionDto(EscrituraImportacionDto.Alta, "Centros", 3, "A|Planta Norte|B")] };
        conAlta.CalcularHuella().Should().NotBe(baseR.CalcularHuella());
        conAlta.CalcularHuella().Should().NotBe((conAlta with { DetalleEscrituras = [new EscrituraImportacionDto(EscrituraImportacionDto.Alta, "Centros", 4, "A|Planta Sur|B")] }).CalcularHuella());
        conAlta.CalcularHuella().Should().NotBe((conAlta with { DetalleEscrituras = [new EscrituraImportacionDto(EscrituraImportacionDto.Actualizacion, "Centros", 3, "A|Planta Norte|B")] }).CalcularHuella());
    }

    [Fact]
    public async Task Confirmar_dos_veces_la_misma_operacion_no_vuelve_a_escribir()
    {
        var e = new Escenario();
        var plan = Plan([FilaEmpresa()]);

        (await e.EjecutarAsync(plan)).Valor.EmpresasCreadas.Should().Be(1);
        var segunda = (await e.EjecutarAsync(plan)).Valor;

        segunda.YaConfirmadaAntes.Should().BeTrue("otra llamada la guardó y esta no tiene el informe: se dice, sin cifras que lo parezcan");
        segunda.EmpresasCreadas.Should().Be(0);
        segunda.Omitidos.Should().BeEmpty("no hay ninguna fila omitida: no se inventa una para avisar");
        e.EmpresaRepositorio.Empresas.Should().ContainSingle();
    }

    [Fact]
    public async Task Sin_ser_Administrador_ni_confirma_ni_previsualiza()
    {
        var e = new Escenario(administrador: false);
        var plan = Plan([FilaEmpresa()]);

        (await e.EjecutarAsync(plan)).EsExitoso.Should().BeFalse();
        (await e.PrevisualizarAsync(plan)).EsExitoso.Should().BeFalse("la vista previa revela valores previos que pueden ser datos personales");
        e.EmpresaRepositorio.Empresas.Should().BeEmpty();
    }

    private static (Escenario Escenario, CaeManager.Domain.Trabajadores.Trabajador Trabajador) EscenarioConTrabajadorExistente(Guid? empresaId = null)
    {
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(gestionada);
        var trabajador = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(
            empresaId ?? gestionada.Id, "Nombre Ficticio", "Apellido Ejemplo", Dni, new DateOnly(1985, 6, 15), "previo@ejemplo.invalid");
        e.Trabajadores.ListaTrabajadores.Add(trabajador);
        return (e, trabajador);
    }

    [Fact]
    public async Task Una_fila_que_el_dominio_rechaza_a_mitad_no_deja_la_entidad_a_medias_ni_pierde_la_sobrescritura_en_el_informe()
    {
        var (e, trabajador) = EscenarioConTrabajadorExistente();
        var puestoDemasiadoLargo = new string('x', 1000);
        var fila = FilaTrabajador(correo: "nuevo@ejemplo.invalid", fila: 9) with { Puesto = puestoDemasiadoLargo, YaExiste = true };

        var previa = (await e.PrevisualizarAsync(Plan(trabajadores: [fila]), reemplazar: true)).Valor;
        var real = (await e.EjecutarAsync(Plan(trabajadores: [fila]), reemplazar: true)).Valor;

        trabajador.Email.Should().Be("previo@ejemplo.invalid", "la fila se omitió: ningún campo suyo puede quedar cambiado");
        real.TrabajadoresActualizados.Should().Be(0);
        real.Omitidos.Should().ContainSingle(o => o.Hoja == "Trabajadores" && o.Fila == 9);
        real.ValoresSobrescritos.Should().BeEmpty();
        real.CamposRellenados.Should().Be(0);
        real.Should().BeEquivalentTo(previa, "la vista previa también valida con el dominio, no solo al escribir");
    }

    [Fact]
    public async Task La_vista_previa_de_una_actualizacion_valida_no_cambia_la_entidad()
    {
        var (e, trabajador) = EscenarioConTrabajadorExistente();

        var previa = (await e.PrevisualizarAsync(
            Plan(trabajadores: [FilaTrabajador(correo: "nuevo@ejemplo.invalid") with { YaExiste = true }]), reemplazar: true)).Valor;

        previa.TrabajadoresActualizados.Should().Be(1);
        trabajador.Email.Should().Be("previo@ejemplo.invalid");
    }

    [Fact]
    public async Task Un_Trabajador_existente_en_otra_Empresa_gestionada_no_se_modifica_y_se_informa()
    {
        var (e, trabajador) = EscenarioConTrabajadorExistente(empresaId: Guid.NewGuid());

        var r = (await e.EjecutarAsync(
            Plan(trabajadores: [FilaTrabajador(correo: "nuevo@ejemplo.invalid") with { YaExiste = true }]), reemplazar: true)).Valor;

        trabajador.Email.Should().Be("previo@ejemplo.invalid");
        r.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("otra Empresa gestionada");
    }

    [Fact]
    public async Task Un_Centro_existente_en_otra_Empresa_gestionada_no_se_modifica_y_se_informa()
    {
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(cliente);
        var centro = new CaeManager.Domain.Centros.Centro(cliente.Id, Guid.NewGuid(), "Planta Norte", direccion: "Dirección previa");
        e.CentroRepositorio.Centros.Add(centro);

        var r = (await e.EjecutarAsync(
            Plan([FilaEmpresa() with { YaExiste = true }], [FilaCliente() with { YaExiste = true }],
                [FilaCentro() with { YaExiste = true }]), reemplazar: true)).Valor;

        centro.Direccion.Should().Be("Dirección previa");
        r.Omitidos.Should().ContainSingle(o => o.Hoja == "Centros").Which.Motivo.Should().Contain("otra Empresa gestionada");
    }

    [Fact]
    public async Task Si_la_primera_fila_de_un_Cliente_repetido_se_rechaza_la_siguiente_si_lo_actualiza()
    {
        const string cifOtraGestionada = "A28017895";
        var e = new Escenario();
        e.Empresas.ListaEmpresas.Add(GestionadaExistente());
        e.Empresas.ListaEmpresas.Add(new Empresa("Otra Gestionada, S.L.", cifOtraGestionada));
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(cliente);
        var rechazada = new ClienteEmpresarialMaestraDto(3, new string('x', 1000), CifCliente, false, CifGestionada, "Nota A", YaExiste: true);
        var valida = new ClienteEmpresarialMaestraDto(4, "Distribuciones Ficticias, S.A.", CifCliente, false, cifOtraGestionada, "Nota B", YaExiste: true);

        var r = (await e.EjecutarAsync(Plan(clientes: [rechazada, valida]), reemplazar: true)).Valor;

        r.Omitidos.Should().ContainSingle(o => o.Hoja == "Clientes empresariales" && o.Fila == 3);
        cliente.Notas.Should().Be("Nota B", "la primera fila válida del Cliente empresarial es la que se aplica");
        r.ClientesActualizados.Should().Be(1);
        r.CamposRellenados.Should().Be(1, "solo la nota de la fila aplicada; la fila rechazada no deja rellenos");
        r.ValoresSobrescritos.Should().BeEmpty("la razón social de la fila rechazada no se sobrescribió");
    }

    [Fact]
    public async Task El_telefono_normalizado_por_el_dominio_al_mismo_valor_no_cuenta_como_sobrescritura()
    {
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(gestionada);
        var trabajador = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(
            gestionada.Id, "Nombre Ficticio", "Apellido Ejemplo", Dni, new DateOnly(1985, 6, 15), "previo@ejemplo.invalid", telefono: "+34600111222", puesto: "Oficial 1ª");
        e.Trabajadores.ListaTrabajadores.Add(trabajador);
        var fila = FilaTrabajador(correo: "previo@ejemplo.invalid") with { Telefono = "0034 600 111 222", YaExiste = true };

        var previa = (await e.PrevisualizarAsync(Plan(trabajadores: [fila]), reemplazar: true)).Valor;
        var real = (await e.EjecutarAsync(Plan(trabajadores: [fila]), reemplazar: true)).Valor;

        trabajador.Telefono.Should().Be("+34600111222");
        real.ValoresSobrescritos.Should().NotContain(v => v.Campo == "Teléfono", "el valor persistido no cambió");
        real.TrabajadoresActualizados.Should().Be(0, "ningún valor persistido cambió");
        real.Should().BeEquivalentTo(previa);
    }

    [Fact]
    public async Task Un_cambio_real_de_telefono_informa_el_valor_persistido_no_el_de_la_celda()
    {
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(gestionada);
        var trabajador = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(
            gestionada.Id, "Nombre Ficticio", "Apellido Ejemplo", Dni, new DateOnly(1985, 6, 15), "previo@ejemplo.invalid", telefono: "+34600111222");
        e.Trabajadores.ListaTrabajadores.Add(trabajador);
        var fila = FilaTrabajador(correo: "previo@ejemplo.invalid") with { Telefono = "0034 611 222 333", YaExiste = true };

        var real = (await e.EjecutarAsync(Plan(trabajadores: [fila]), reemplazar: true)).Valor;

        real.ValoresSobrescritos.Should().ContainSingle(v => v.Campo == "Teléfono")
            .Which.ValorNuevo.Should().Be(trabajador.Telefono).And.Be("+34611222333");
    }

    [Fact]
    public async Task Reemplazar_devuelve_a_gestion_CAE_un_Centro_existente_bajo_el_candado_y_entrega_sus_accesos_de_plataforma_solo_para_Documentos_de_Empresa()
    {
        // Regla A-1: el Centro que vuelve a gestión CAE recibe en sus accesos de plataforma los Documentos de Empresa que
        // exige, igual que EstablecerGestionCaeCentro. El Centro se lee y se cambia bajo el candado.
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(cliente);
        var centro = new Centro(cliente.Id, gestionada.Id, "Planta Norte", direccion: "Calle Ficticia 1, 28000 Ciudad");
        centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        e.CentroRepositorio.Centros.Add(centro);
        var acceso = CanalGestionDocumental.DePlataforma(centro.Id, "Plataforma", Guid.NewGuid(), null, null, null);
        e.Centros.ListaCanalesGestionDocumental.Add(acceso);
        e.Centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(centro.Id, "Correo CAE", "cae@ejemplo.invalid", null));
        e.Serializacion.AlTomarElCandado = () =>
        {
            centro.GestionCae.Should().Be(ModalidadGestionCae.SinGestionCae, "el Centro se lee y se cambia bajo el candado");
            e.Altas.Recibidas.Should().BeEmpty();
        };

        var r = await e.EjecutarAsync(
            Plan([FilaEmpresa() with { YaExiste = true }], [FilaCliente() with { YaExiste = true }],
                [FilaCentro() with { YaExiste = true }]), reemplazar: true);

        r.EsExitoso.Should().BeTrue();
        centro.GestionCae.Should().Be(ModalidadGestionCae.ConGestionCae);
        e.Serializacion.Llamadas.Should().Be(1);
        var alta = e.Altas.Recibidas.Should().ContainSingle().Subject;
        alta.Canales.Should().BeEquivalentTo([acceso], "el acceso por correo nunca acredita");
        alta.CentrosQueVuelvenAGestionCae.Should().BeEquivalentTo([centro.Id]);
        alta.SoloDocumentosDeEmpresa.Should().BeTrue("los Documentos de Trabajador no cambian");
    }

    [Fact]
    public async Task Reemplazando_compara_la_vista_previa_con_la_modalidad_releida_bajo_el_candado_y_no_escribe_si_cambio()
    {
        // Revisión Codex de la PR #2104, ronda 1, hallazgo MEDIO: el contexto (uno por circuito) ya rastreaba el Centro
        // con gestión CAE y otra operación lo dejó sin ella; sin relectura, la fila «con gestión CAE» no vería cambio y el
        // Centro se quedaría sin gestión CAE y sin acreditar. Desde la revisión Codex de la PR #2164 (r1, MEDIO 1), la
        // vista previa mostrada no incluía ese cambio de modalidad: la confirmación lo detecta releyendo bajo el candado
        // y no escribe nada.
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(cliente);
        var centro = new Centro(cliente.Id, gestionada.Id, "Planta Norte", direccion: "Calle Ficticia 1, 28000 Ciudad");
        e.CentroRepositorio.Centros.Add(centro);
        var acceso = CanalGestionDocumental.DePlataforma(centro.Id, "Plataforma", Guid.NewGuid(), null, null, null);
        e.Centros.ListaCanalesGestionDocumental.Add(acceso);
        e.Serializacion.AlTomarElCandado = () =>
            e.CentroRepositorio.CambioEnLaBase = c => c.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }], [FilaCliente() with { YaExiste = true }],
            [FilaCentro() with { YaExiste = true }]);

        var r = await e.EjecutarAsync(plan, reemplazar: true);

        r.Error.Should().Be(ErroresImportacionMaestra.VistaPreviaCambiada,
            "la vista previa no mostró el cambio de modalidad que la base tiene bajo el candado");
        centro.GestionCae.Should().Be(ModalidadGestionCae.SinGestionCae, "no se escribe lo que la vista previa no mostró");
        e.Altas.Recibidas.Should().BeEmpty();
        e.Serializacion.UltimoResultado!.EsFallido.Should().BeTrue("la transacción del candado se deshace");
        (await e.Operaciones.ExisteAsync(plan.OperacionId)).Should().BeFalse("la operación no se consume: se puede confirmar tras revisar");

        // Revisada de nuevo la vista previa (ya con el cambio), confirmar sí escribe y devuelve el Centro a gestión CAE.
        e.Serializacion.AlTomarElCandado = null;
        var segunda = await e.EjecutarAsync(plan, reemplazar: true);
        segunda.EsExitoso.Should().BeTrue();
        segunda.Valor.ValoresSobrescritos.Should().ContainSingle(v => v.Campo == "Modalidad de gestión CAE");
        centro.GestionCae.Should().Be(ModalidadGestionCae.ConGestionCae);
        var alta = e.Altas.Recibidas.Should().ContainSingle().Subject;
        alta.Canales.Should().BeEquivalentTo([acceso]);
        alta.CentrosQueVuelvenAGestionCae.Should().BeEquivalentTo([centro.Id]);
    }

    [Fact]
    public async Task Reemplazando_no_casa_una_fila_de_Centro_por_el_CIF_que_la_Empresa_tenia_antes_del_candado()
    {
        // Revisión Codex de la PR #2104, ronda 2, hallazgo MEDIO 1: el contexto (uno por circuito) ya rastreaba la Empresa
        // gestionada con su CIF anterior y otra operación se lo cambió mientras esta esperaba el candado. Sin relectura,
        // la fila de Centro casaría por el CIF viejo, devolvería el Centro a gestión CAE y acreditaría sus Documentos.
        const string cifNuevo = "A28017895";
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(cliente);
        var centro = new Centro(cliente.Id, gestionada.Id, "Planta Norte", direccion: "Calle Ficticia 1, 28000 Ciudad");
        centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        e.CentroRepositorio.Centros.Add(centro);
        e.Centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.DePlataforma(centro.Id, "Plataforma", Guid.NewGuid(), null, null, null));
        e.Serializacion.AlTomarElCandado = () => e.EmpresaRepositorio.CambioEnLaBase = emp =>
        {
            if (emp.Id == gestionada.Id && emp.Cif != cifNuevo)
                emp.Actualizar(emp.RazonSocial, cifNuevo, emp.Cnae, emp.ConvenioAplicable, emp.EsActividadAnexoI);
        };

        var plan = Plan(centros: [FilaCentro() with { YaExiste = true }]);

        var r = await e.EjecutarAsync(plan, reemplazar: true);

        // Revisión Codex de la PR #2164, r1, MEDIO 1: la vista previa mostró el Centro devuelto a gestión CAE; releído bajo
        // el candado, se omitiría. No coincide con lo mostrado: no se escribe nada.
        r.Error.Should().Be(ErroresImportacionMaestra.VistaPreviaCambiada);
        e.Serializacion.Llamadas.Should().Be(1);
        centro.GestionCae.Should().Be(ModalidadGestionCae.SinGestionCae);
        e.Altas.Recibidas.Should().BeEmpty("ningún Centro vuelve a gestión CAE");

        var revisada = await e.PrevisualizarAsync(plan, reemplazar: true);
        revisada.Valor.Omitidos.Should().ContainSingle(o => o.Hoja == "Centros", "el CIF de la fila ya no es el de ninguna Empresa gestionada");
    }

    [Fact]
    public async Task Reemplazando_compara_cada_Trabajador_con_lo_releido_bajo_el_candado()
    {
        // Revisión Codex de la PR #2104, ronda 2, hallazgo MEDIO 1 (lectura de Trabajadores): otra operación cambió el
        // correo mientras esta esperaba el candado. Sin relectura, el archivo coincidiría con el valor viejo, no se
        // escribiría nada y el informe no avisaría de la sobrescritura.
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(cliente);
        var centro = new Centro(cliente.Id, gestionada.Id, "Planta Norte", direccion: "Calle Ficticia 1, 28000 Ciudad");
        centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        e.CentroRepositorio.Centros.Add(centro);
        var trabajador = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(
            gestionada.Id, "Nombre Ficticio", "Apellido Ejemplo", Dni, new DateOnly(1985, 6, 15), "previo@ejemplo.invalid",
            puesto: "Oficial 1ª");
        e.Trabajadores.ListaTrabajadores.Add(trabajador);
        e.Serializacion.AlTomarElCandado = () => e.TrabajadorRepositorio.CambioEnLaBase = t =>
        {
            if (t.Email == "previo@ejemplo.invalid")
                t.Actualizar(t.Nombre, t.Apellidos, t.FechaNacimiento, "otro@ejemplo.invalid", t.Observaciones, t.Alias, t.Telefono, t.Puesto);
        };

        var plan = Plan(centros: [FilaCentro() with { YaExiste = true }],
            trabajadores: [FilaTrabajador(correo: "previo@ejemplo.invalid") with { YaExiste = true }]);

        var r = await e.EjecutarAsync(plan, reemplazar: true);

        // Revisión Codex de la PR #2164, r1, MEDIO 1: la vista previa no mostró ninguna sobrescritura del correo; bajo el
        // candado, la habría. No se escribe un valor previo que nadie vio.
        r.Error.Should().Be(ErroresImportacionMaestra.VistaPreviaCambiada);
        e.Serializacion.Llamadas.Should().Be(1);
        trabajador.Email.Should().Be("otro@ejemplo.invalid", "el valor que otro puso en la base no se sobrescribe sin mostrarlo");

        e.Serializacion.AlTomarElCandado = null;
        var segunda = await e.EjecutarAsync(plan, reemplazar: true);
        segunda.EsExitoso.Should().BeTrue();
        trabajador.Email.Should().Be("previo@ejemplo.invalid", "revisada la vista previa, el archivo reemplaza el valor que hay en la base");
        segunda.Valor.TrabajadoresActualizados.Should().Be(1);
        segunda.Valor.ValoresSobrescritos.Should().ContainSingle(v => v.Campo == "Correo")
            .Which.ValorPrevio.Should().Be("otro@ejemplo.invalid");
    }

    [Fact]
    public async Task La_perdedora_de_dos_confirmaciones_con_candado_responde_ya_ejecutada_y_deshace_la_transaccion()
    {
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(cliente);
        var centro = new Centro(cliente.Id, gestionada.Id, "Planta Norte", direccion: "Calle Ficticia 1, 28000 Ciudad");
        centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        e.CentroRepositorio.Centros.Add(centro);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }], [FilaCliente() with { YaExiste = true }],
            [FilaCentro() with { YaExiste = true }]);
        // La otra confirmación gana mientras esta espera el candado.
        e.Serializacion.AlTomarElCandado = () => e.Operaciones.ConfirmarDesdeOtraEjecucion(plan.OperacionId);

        var r = await e.EjecutarAsync(plan, reemplazar: true);

        r.EsExitoso.Should().BeTrue("para quien llama es «ya ejecutada»");
        r.Valor.YaConfirmadaAntes.Should().BeTrue("la guardó otra confirmación: esta no tiene su informe");
        e.Serializacion.UltimoResultado!.EsFallido.Should().BeTrue("la transacción del candado se deshace");
    }

    [Fact]
    public async Task La_perdedora_que_confirma_entre_la_comprobacion_y_el_guardado_choca_en_el_indice_de_la_operacion()
    {
        // La otra confirmación de la misma operación guarda después de la comprobación bajo el candado (que no la vio)
        // y antes del guardado de esta: la marca de la operación choca en el índice único y no se escribe nada.
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(gestionada);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        var lecturas = 0;
        // Lecturas tras la vista previa: la comprobación (1) y la escritura (2).
        e.EmpresaRepositorio.CambioEnLaBase = emp =>
        {
            if (emp.Id == gestionada.Id && ++lecturas == 2)
                e.Operaciones.ConfirmarDesdeOtraEjecucion(plan.OperacionId);
        };

        var r = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        r.EsExitoso.Should().BeTrue("para quien llama es «ya ejecutada»");
        r.Valor.YaConfirmadaAntes.Should().BeTrue("la guardó otra confirmación: esta no tiene su informe");
        e.Serializacion.UltimoResultado!.EsFallido.Should().BeTrue("la transacción del candado se deshace");
    }

    [Fact]
    public async Task En_Completar_un_Centro_que_otra_importacion_crea_mientras_esta_espera_el_candado_no_se_duplica()
    {
        // Revisión Codex de la PR #2164, r2, MEDIO 2: la vista previa mostró el alta del Centro porque no existía. Otra
        // importación maestra del mismo Tenant lo crea y guarda mientras esta espera el candado. No hay índice único por
        // Cliente empresarial y nombre del Centro: solo la relectura BAJO el candado ve el Centro nuevo, y entonces lo que
        // se escribiría ya no es lo mostrado.
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(cliente);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }], [FilaCliente() with { YaExiste = true }], [FilaCentro()]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        previa.CentrosCreados.Should().Be(1);
        e.Serializacion.AlTomarElCandado = () =>
            e.CentroRepositorio.Centros.Add(new Centro(cliente.Id, gestionada.Id, "Planta Norte", direccion: "Calle Ficticia 1, 28000 Ciudad"));

        var r = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        e.Serializacion.Llamadas.Should().Be(1, "Completar también confirma bajo el candado");
        r.Error.Should().Be(ErroresImportacionMaestra.VistaPreviaCambiada);
        e.CentroRepositorio.Centros.Should().ContainSingle(c => c.Nombre == "Planta Norte", "el Centro no se duplica");
        e.Serializacion.UltimoResultado!.EsFallido.Should().BeTrue("la transacción del candado se deshace");
        (await e.Operaciones.ExisteAsync(plan.OperacionId)).Should().BeFalse();
    }

    [Fact]
    public async Task Un_reintento_tras_confirmar_bajo_el_candado_devuelve_el_informe_de_lo_escrito_y_no_vuelve_a_crear()
    {
        // La estrategia de reintentos repite la operación cuando el primer intento confirmó pero se comunicó como un error
        // transitorio. El reintento relee y vería el Centro que el primero creó: sin comprobar antes la operación bajo el
        // candado, respondería «la vista previa cambió» por una importación que sí se hizo. Y no responde con cifras a cero:
        // devuelve el informe de lo que el primer intento escribió (revisión Codex de la PR #2164, r3, MEDIO 2).
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(cliente);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }], [FilaCliente() with { YaExiste = true }], [FilaCentro()]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        e.Serializacion.AntesDeReintentarTrasConfirmar = () => { };

        var r = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        r.EsExitoso.Should().BeTrue();
        e.Serializacion.Llamadas.Should().Be(1);
        r.Valor.YaConfirmadaAntes.Should().BeFalse("esta misma confirmación lo escribió: es su informe");
        r.Valor.CentrosCreados.Should().Be(1);
        r.Valor.CamposRellenados.Should().Be(previa.CamposRellenados);
        r.Valor.CalcularHuella().Should().Be(previa.CalcularHuella(), "el informe es exactamente lo que se escribió, que es lo mostrado");
        e.CentroRepositorio.Centros.Should().ContainSingle(c => c.Nombre == "Planta Norte");
    }

    [Fact]
    public async Task Un_reintento_tras_un_commit_fallido_y_otra_confirmacion_de_la_misma_operacion_no_devuelve_el_informe_revertido()
    {
        // Revisión Codex de la PR #2164, r4, MEDIO 1: el primer intento guarda, pero su commit falla y la transacción se
        // deshace; antes del reintento, otra confirmación guarda la misma operación. Lo que el primer intento calculó no
        // es lo escrito: el reintento responde «ya confirmada», sin informe.
        var e = new Escenario();
        e.Empresas.ListaEmpresas.Add(GestionadaExistente());
        var plan = Plan([FilaEmpresa() with { YaExiste = true }]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        previa.CamposRellenados.Should().BeGreaterThan(0);
        e.Serializacion.AntesDeReintentarTrasConfirmar = () =>
        {
            e.Operaciones.RevertirUltimoGuardado();
            e.Operaciones.ConfirmarDesdeOtraEjecucion(plan.OperacionId);
        };

        var r = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        r.EsExitoso.Should().BeTrue();
        r.Valor.YaConfirmadaAntes.Should().BeTrue("el intento que lo calculó se revirtió; lo guardó otra confirmación");
        r.Valor.CamposRellenados.Should().Be(0);
        r.Valor.DetalleCamposRellenados.Should().BeEmpty();
    }

    [Fact]
    public async Task Confirmar_registra_el_exito_en_el_Historial_en_el_mismo_guardado_que_lo_escrito()
    {
        // Revisión Codex de la PR #2164, r4, MEDIO 2: la entrada de éxito no es una operación posterior y separada; va
        // en el guardado de la marca de la operación, así que «ya confirmada» siempre remite a un Historial que la tiene.
        var e = new Escenario();
        var plan = Plan([FilaEmpresa()], [FilaCliente()], [FilaCentro()], [FilaTrabajador()]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        e.Historial.Registros.Should().BeEmpty("la vista previa no registra nada");
        var enElGuardado = -1;
        e.Operaciones.AlGuardar = () => enElGuardado = e.Historial.Registros.Count;

        var r = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        r.EsExitoso.Should().BeTrue();
        enElGuardado.Should().Be(1, "la entrada del Historial va en el mismo guardado que la marca de la operación");
        var registro = e.Historial.Registros.Should().ContainSingle().Subject;
        registro.Exitosa.Should().BeTrue();
        registro.Plantilla.Should().Be(EjecutarImportacionMaestraCommand.PlantillaHistorial);
        registro.NombreArchivo.Should().Be(Escenario.NombreArchivo);
        registro.EjecutadaPorUsuarioId.Should().Be(e.UsuarioId);
        registro.TotalCreados.Should().Be(r.Valor.EmpresasCreadas + r.Valor.ClientesCreados + r.Valor.RelacionesCreadas
                                          + r.Valor.CentrosCreados + r.Valor.TrabajadoresCreados).And.Be(5);
        registro.TotalAdvertencias.Should().Be(r.Valor.Advertencias.Count);
        registro.TotalOmitidos.Should().Be(r.Valor.Omitidos.Count);

        var otra = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        otra.Valor.YaConfirmadaAntes.Should().BeTrue();
        e.Historial.Registros.Should().ContainSingle("una confirmación repetida no añade otra entrada");
    }

    [Fact]
    public async Task Altas_y_bajas_compensadas_de_Centros_entre_la_vista_previa_y_confirmar_piden_revisarla()
    {
        // Revisión Codex de la PR #2164, r3, MEDIO 1: la vista previa iba a crear el Centro A (no existía) y a dejar el B
        // como estaba. Otra sesión crea A y da de baja B antes de confirmar. Las cifras no cambian (un Centro creado), pero
        // el que se crearía es otro.
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(cliente);
        var filaA = FilaCentro(fila: 3) with { Nombre = "Planta Norte" };
        var filaB = FilaCentro(fila: 4) with { Nombre = "Planta Sur" };
        var b = new Centro(cliente.Id, gestionada.Id, filaB.Nombre, filaB.CodigoCentro, filaB.Direccion, filaB.Contacto);
        e.CentroRepositorio.Centros.Add(b);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }], [FilaCliente() with { YaExiste = true }], [filaA, filaB]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        previa.CentrosCreados.Should().Be(1);
        previa.CentrosActualizados.Should().Be(0);
        previa.DetalleEscrituras.Should().ContainSingle(w => w.Hoja == "Centros")
            .Which.Should().Be(new EscrituraImportacionDto(EscrituraImportacionDto.Alta, "Centros", 3, $"{CifCliente}|Planta Norte|{CifGestionada}"));

        e.CentroRepositorio.Centros.Add(new Centro(cliente.Id, gestionada.Id, filaA.Nombre, filaA.CodigoCentro, filaA.Direccion, filaA.Contacto));
        e.CentroRepositorio.Centros.Remove(b);
        var compensada = (await e.PrevisualizarAsync(plan)).Valor;
        compensada.CentrosCreados.Should().Be(1, "las cifras de la vista previa no cambian");
        compensada.CentrosActualizados.Should().Be(0);
        compensada.CamposRellenados.Should().Be(previa.CamposRellenados);

        var r = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        r.Error.Should().Be(ErroresImportacionMaestra.VistaPreviaCambiada);
        e.CentroRepositorio.Centros.Should().NotContain(c => c.Nombre == "Planta Sur", "no se crea un Centro que la vista previa no mostró");
        (await e.Operaciones.ExisteAsync(plan.OperacionId)).Should().BeFalse();
    }

    [Fact]
    public async Task Relaciones_Empresariales_compensadas_entre_la_vista_previa_y_confirmar_piden_revisarla()
    {
        // Revisión Codex de la PR #2164, r3, MEDIO 1: la vista previa iba a crear la Relación Empresarial gestionada → Y (la
        // de gestionada → Z ya estaba vigente). Otra operación crea gestionada → Y y termina gestionada → Z antes de
        // confirmar. Sigue habiendo una relación creada, pero sería otra pareja.
        const string cifZ = "A28017895";
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var y = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var z = Empresa.CrearComoCliente("Suministros Ficticios, S.A.", cifZ, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(y);
        e.Empresas.ListaEmpresas.Add(z);
        var gestionadaZ = CaeManager.Domain.RelacionesEmpresariales.RelacionEmpresarial.Crear(gestionada.Id, z.Id, DateTime.UtcNow);
        e.Empresas.ListaRelacionesEmpresariales.Add(gestionadaZ);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }],
            [FilaCliente() with { YaExiste = true },
             new ClienteEmpresarialMaestraDto(4, "Suministros Ficticios, S.A.", cifZ, EsCritico: false, CifGestionada, null, YaExiste: true)]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        previa.RelacionesCreadas.Should().Be(1);
        previa.DetalleEscrituras.Should().ContainSingle(w => w.Operacion == EscrituraImportacionDto.Relacion)
            .Which.Clave.Should().Be($"{CifGestionada} → {CifCliente}");

        e.Empresas.ListaRelacionesEmpresariales.Add(
            CaeManager.Domain.RelacionesEmpresariales.RelacionEmpresarial.Crear(gestionada.Id, y.Id, DateTime.UtcNow));
        gestionadaZ.Cerrar(DateTime.UtcNow);
        var compensada = (await e.PrevisualizarAsync(plan)).Valor;
        compensada.RelacionesCreadas.Should().Be(1, "las cifras de la vista previa no cambian");

        var r = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        r.Error.Should().Be(ErroresImportacionMaestra.VistaPreviaCambiada);
        e.Relaciones.Agregadas.Should().BeEmpty("no se crea una Relación Empresarial que la vista previa no mostró");
        (await e.Operaciones.ExisteAsync(plan.OperacionId)).Should().BeFalse();
    }

    [Fact]
    public async Task Cada_cifra_de_escritura_tiene_su_lista_de_altas_actualizaciones_y_relaciones()
    {
        // Ninguna cifra queda sin la lista que identifica lo que hay detrás (revisión Codex de la PR #2164, r3, MEDIO 1).
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        e.Empresas.ListaEmpresas.Add(gestionada);
        var plan = Plan([FilaEmpresa() with { YaExiste = true }], [FilaCliente()], [FilaCentro()], [FilaTrabajador()]);

        var r = (await e.PrevisualizarAsync(plan)).Valor;

        int Cuantas(string operacion, string hoja) => r.DetalleEscrituras.Count(w => w.Operacion == operacion && w.Hoja == hoja);
        Cuantas(EscrituraImportacionDto.Actualizacion, "Empresas").Should().Be(r.EmpresasActualizadas).And.Be(1);
        Cuantas(EscrituraImportacionDto.Alta, "Clientes empresariales").Should().Be(r.ClientesCreados).And.Be(1);
        Cuantas(EscrituraImportacionDto.Relacion, "Clientes empresariales").Should().Be(r.RelacionesCreadas).And.Be(1);
        Cuantas(EscrituraImportacionDto.Alta, "Centros").Should().Be(r.CentrosCreados).And.Be(1);
        Cuantas(EscrituraImportacionDto.Alta, "Trabajadores").Should().Be(r.TrabajadoresCreados).And.Be(1);
        r.DetalleEscrituras.Should().HaveCount(5);
        r.DetalleCamposRellenados.Should().HaveCount(r.CamposRellenados);
    }

    [Fact]
    public async Task Completar_vacios_no_cambia_la_modalidad_y_confirma_bajo_el_candado()
    {
        var e = new Escenario();
        var gestionada = GestionadaExistente();
        var cliente = Empresa.CrearComoCliente("Distribuciones Ficticias, S.A.", CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        e.Empresas.ListaEmpresas.Add(gestionada);
        e.Empresas.ListaEmpresas.Add(cliente);
        var centro = new Centro(cliente.Id, gestionada.Id, "Planta Norte", direccion: "Calle Ficticia 1, 28000 Ciudad");
        centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        e.CentroRepositorio.Centros.Add(centro);

        var r = await e.EjecutarAsync(
            Plan([FilaEmpresa() with { YaExiste = true }], [FilaCliente() with { YaExiste = true }],
                [FilaCentro() with { YaExiste = true }]));

        r.EsExitoso.Should().BeTrue();
        centro.GestionCae.Should().Be(ModalidadGestionCae.SinGestionCae);
        e.Serializacion.Llamadas.Should().Be(1, "confirmar corre siempre bajo el candado (revisión Codex de la PR #2164, r2, MEDIO 2)");
        e.Altas.Recibidas.Should().BeEmpty();
    }

    [Fact]
    public async Task D_P11_con_la_Empresa_propia_la_vista_previa_omite_sin_avisar_y_confirmar_avisa_a_Soporte_TALVEG()
    {
        var e = new Escenario();
        e.Empresas.ListaEmpresas.Add(new Empresa("Organización propia, S.L.", CifCliente));
        var alertas = new CaeManager.Application.Tests.Common.AlertaOperativaFalsa();
        e.Limite = CaeManager.Application.Tests.Empresas.LimitesDePrueba.Sobre(e.Empresas, alertas);
        var plan = Plan([FilaEmpresa()]);

        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        previa.EmpresasCreadas.Should().Be(0);
        previa.Omitidos.Should().NotBeEmpty();
        alertas.Alertas.Should().BeEmpty("una vista previa no es un intento");

        var r = (await e.EjecutarAsync(plan)).Valor;
        r.EmpresasCreadas.Should().Be(0);
        e.EmpresaRepositorio.Empresas.Should().BeEmpty();
        alertas.Alertas.Should().ContainSingle();
    }

    [Fact]
    public async Task D_P11_sin_Empresa_propia_la_maestra_crea_la_primera()
    {
        var e = new Escenario();
        e.Limite = CaeManager.Application.Tests.Empresas.LimitesDePrueba.Sobre(e.Empresas, new CaeManager.Application.Tests.Common.AlertaOperativaFalsa());

        var r = (await e.EjecutarAsync(Plan([FilaEmpresa()]))).Valor;

        r.EmpresasCreadas.Should().Be(1);
    }

    [Fact]
    public async Task D_P11_la_maestra_crea_la_primera_Empresa_propia_y_omite_las_demas_con_un_solo_aviso()
    {
        var e = new Escenario();
        var alertas = new CaeManager.Application.Tests.Common.AlertaOperativaFalsa();
        e.Limite = CaeManager.Application.Tests.Empresas.LimitesDePrueba.Sobre(e.Empresas, alertas);
        var plan = Plan(
        [
            FilaEmpresa(fila: 3),
            FilaEmpresa(fila: 4) with { RazonSocial = "Segunda propia, S.L.", Cif = "B12345674" },
            FilaEmpresa(fila: 5) with { RazonSocial = "Tercera propia, S.L.", Cif = "B10380186" },
        ]);

        var r = (await e.EjecutarAsync(plan)).Valor;

        r.EmpresasCreadas.Should().Be(1, "las filas sin guardar de la misma importación también cuentan");
        e.EmpresaRepositorio.Empresas.Should().ContainSingle().Which.RazonSocial.Should().Be("Industrias Ficticias, S.L.");
        alertas.Alertas.Should().ContainSingle("un aviso por comando, no por fila");
    }

    // Revisión puente de la PR #2193, BAJO 1 y 3: el aviso de las filas omitidas sale solo de la confirmación que guarda
    // la marca de su operación, y después de guardarla.

    private static (Escenario Escenario, CaeManager.Application.Tests.Common.AlertaOperativaFalsa Alertas) EscenarioConLaEmpresaPropia()
    {
        var e = new Escenario();
        e.Empresas.ListaEmpresas.Add(new Empresa("Organización propia, S.L.", CifCliente));
        var alertas = new CaeManager.Application.Tests.Common.AlertaOperativaFalsa();
        e.Limite = CaeManager.Application.Tests.Empresas.LimitesDePrueba.Sobre(e.Empresas, alertas);
        return (e, alertas);
    }

    [Fact]
    public async Task D_P11_la_maestra_avisa_despues_de_guardar_la_marca_y_no_antes()
    {
        var (e, alertas) = EscenarioConLaEmpresaPropia();
        var avisosAlGuardar = -1;
        e.Operaciones.AlGuardar = () => avisosAlGuardar = alertas.Alertas.Count();

        var r = await e.EjecutarAsync(Plan([FilaEmpresa()]));

        r.Valor.Omitidos.Should().NotBeEmpty();
        avisosAlGuardar.Should().Be(0, "al guardar la marca el aviso aún no ha salido");
        alertas.Alertas.Should().ContainSingle();
    }

    [Fact]
    public async Task D_P11_la_maestra_si_otra_confirmacion_gana_la_marca_en_el_guardado_no_avisa()
    {
        var (e, alertas) = EscenarioConLaEmpresaPropia();
        var plan = Plan([FilaEmpresa()]);
        e.Operaciones.AlGuardar = () => e.Operaciones.ConfirmarDesdeOtraEjecucion(plan.OperacionId);

        var r = await e.EjecutarAsync(plan);

        r.EsExitoso.Should().BeTrue("para quien llama es «ya ejecutada»");
        r.Valor.YaConfirmadaAntes.Should().BeTrue();
        alertas.Alertas.Should().BeEmpty("esta confirmación no guardó la marca");
    }

    [Fact]
    public async Task D_P11_la_maestra_si_la_otra_confirmacion_gana_antes_de_recorrer_las_filas_no_avisa()
    {
        var (e, alertas) = EscenarioConLaEmpresaPropia();
        var plan = Plan([FilaEmpresa()]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        // La otra confirmación guarda la marca tras la consulta inicial de esta: la relectura bajo el candado la ve.
        e.Operaciones.TrasLaPrimeraConsulta = () => e.Operaciones.ConfirmarDesdeOtraEjecucion(plan.OperacionId);

        var r = await e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        r.Valor.YaConfirmadaAntes.Should().BeTrue();
        alertas.Alertas.Should().BeEmpty("la operación la guardó otra: esta no ha rechazado nada");
    }

    [Fact]
    public async Task D_P11_la_maestra_si_falla_el_guardado_de_la_marca_no_avisa()
    {
        var (e, alertas) = EscenarioConLaEmpresaPropia();
        var plan = Plan([FilaEmpresa()]);
        var previa = (await e.PrevisualizarAsync(plan)).Valor;
        e.Operaciones.AlGuardar = () => throw new InvalidOperationException("guardado fallido");

        var act = () => e.ConfirmarAsync(plan, reemplazar: false, previa.CalcularHuella());

        await act.Should().ThrowAsync<InvalidOperationException>();
        alertas.Alertas.Should().BeEmpty();
    }

    // ---- #1991: los duplicados de CIF y de razón social se comprueban sobre una lectura, no con una consulta por fila ----

    /// <summary>Un CIF de letra B válido por su dígito de control, distinto para cada <paramref name="n"/>.</summary>
    private static string CifValido(int n)
    {
        var digitos = (1000000 + n).ToString("D7", System.Globalization.CultureInfo.InvariantCulture);
        var suma = 0;
        for (var i = 0; i < 7; i++)
        {
            var d = digitos[i] - '0';
            suma += i % 2 == 0 ? (d * 2 / 10) + (d * 2 % 10) : d;
        }
        return $"B{digitos}{(10 - (suma % 10)) % 10}";
    }

    private static async Task<(int Lecturas, int Unitarias, ResultadoImportacionMaestraDto Resultado)> ImportarClientesAsync(int clientes)
    {
        var e = new Escenario();
        var plan = Plan([FilaEmpresa()], [.. Enumerable.Range(1, clientes).Select(i =>
            new ClienteEmpresarialMaestraDto(3 + i, $"Cliente Ficticio {i}, S.A.", CifValido(i), EsCritico: false, CifGestionada, null, YaExiste: false, Cnae: "43.21", OrganizacionSpa: "No tiene SPA"))]);

        var r = await e.EjecutarAsync(plan);

        r.EsExitoso.Should().BeTrue();
        return (e.EmpresaRepositorio.LecturasDeIdentidades, e.EmpresaRepositorio.ConsultasDeDuplicadoUnitarias, r.Valor);
    }

    [Fact]
    public async Task Las_lecturas_de_duplicados_no_crecen_con_las_filas()
    {
        var una = await ImportarClientesAsync(1);
        var veinte = await ImportarClientesAsync(20);

        una.Resultado.ClientesCreados.Should().Be(1, "control: la fila se escribe");
        veinte.Resultado.ClientesCreados.Should().Be(20, "control: las veinte filas se escriben");
        veinte.Unitarias.Should().Be(0, "ni el CIF ni la razón social de ninguna fila se consultan uno a uno");
        una.Unitarias.Should().Be(0);
        veinte.Lecturas.Should().Be(una.Lecturas, "una lectura del catálogo por pasada, sean cuantas sean las filas")
            .And.BeGreaterThan(0, "control: el catálogo se lee");
    }

    [Fact]
    public async Task Un_CIF_del_plan_dado_de_baja_sigue_parando_la_importacion()
    {
        var e = new Escenario();
        var baja = new Empresa("Distribuciones Antiguas, S.A.", CifCliente, cnae: null, convenioAplicable: null);
        baja.MarcarComoEliminado(Guid.NewGuid());
        e.EmpresaRepositorio.Empresas.Add(baja);

        var r = await e.EjecutarAsync(Plan([FilaEmpresa()], [FilaCliente()]));

        r.EsExitoso.Should().BeFalse();
        r.Error.Should().BeEquivalentTo(DuplicadosEmpresa.ErrorDeBajaEnImportacion(CifCliente));
        e.EmpresaRepositorio.ConsultasDeDuplicadoUnitarias.Should().Be(0);
    }

    [Fact]
    public async Task Una_razon_social_de_una_baja_sigue_omitiendo_la_fila_con_el_motivo_de_baja()
    {
        var e = new Escenario();
        var baja = new Empresa("Distribuciones Ficticias, S.A.", CifValido(7), cnae: null, convenioAplicable: null);
        baja.MarcarComoEliminado(Guid.NewGuid());
        e.EmpresaRepositorio.Empresas.Add(baja);
        var motivoBaja = DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: true).Mensaje;

        var previa = (await e.PrevisualizarAsync(Plan([FilaEmpresa()], [FilaCliente()]))).Valor;

        previa.ClientesCreados.Should().Be(0);
        previa.Omitidos.Should().ContainSingle().Which.ToString().Should().Contain(motivoBaja);
        e.EmpresaRepositorio.ConsultasDeDuplicadoUnitarias.Should().Be(0);
    }
}
