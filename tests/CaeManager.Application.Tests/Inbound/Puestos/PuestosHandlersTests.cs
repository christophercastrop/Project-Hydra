using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Puestos;
using CaeManager.Application.Inbound.Puestos.Commands.CrearPuesto;
using CaeManager.Application.Inbound.Puestos.Commands.EditarPuesto;
using CaeManager.Application.Inbound.Puestos.Commands.HabilitarPuesto;
using CaeManager.Application.Inbound.Puestos.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Puestos;
using FluentAssertions;
using Xunit;
using TipoDocumentoDominio = CaeManager.Domain.Documentos.TipoDocumento;

namespace CaeManager.Application.Tests.Inbound.Puestos;

/// <summary>
/// Puestos de un Cliente empresarial: lo que está fuera de la cartera del Gestor CAE responde como si no existiera y no guarda
/// nada, los guardados exigen la versión leída, y habilitar un puesto común no cambia el catálogo.
/// </summary>
public class PuestosHandlersTests
{
    private readonly Empresa _cliente = Empresa.CrearComoCliente("Cliente empresarial de la cartera", "B10380186", false, null, null);
    private readonly Empresa _otroCliente = Empresa.CrearComoCliente("Alfa, de otra cartera", "B10380202", false, null, null);
    private readonly PuestoCatalogo _comun = PuestoCatalogo.Nuevo("comun", "Puesto común");
    private readonly RepositorioFalso _puestos = new();
    private readonly TipoDocumentoRepositorioFalso _tipos = new();
    private readonly CatalogoBaseQueryContextFalso _catalogo = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private IAutorizacionInbound _autorizacion = new AutorizacionInboundQuePermite();

    public PuestosHandlersTests()
    {
        _empresas.ListaEmpresas.AddRange([_cliente, _otroCliente]);
        _catalogo.Puestos.Add(_comun);
    }

    private AlcanceDatosServiceFalso Acotado() => new(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente.Id]);

    private static AlcanceDatosServiceFalso Portal() => new(tieneAccesoTotal: false, ladoDeGestion: false, centroIdsParaGestion: []);

    private Task<Domain.Common.Result<Guid>> CrearAsync(Guid clienteId, DatosPuesto datos, IAlcanceDatosService? alcance = null) =>
        new CrearPuestoCommandHandler(_puestos, _empresas, _tipos, alcance ?? Acotado(), _unitOfWork, _autorizacion)
            .Handle(new CrearPuestoCommand(clienteId, datos), default);

    private Task<Domain.Common.Result> EditarAsync(Guid puestoId, DatosPuesto datos, Guid version, IAlcanceDatosService? alcance = null) =>
        new EditarPuestoCommandHandler(_puestos, _tipos, alcance ?? Acotado(), _unitOfWork, _autorizacion)
            .Handle(new EditarPuestoCommand(puestoId, datos, version), default);

    private Task<Domain.Common.Result> HabilitarAsync(
        Guid clienteId, Guid puestoId, bool habilitado, Guid? version, IAlcanceDatosService? alcance = null) =>
        new HabilitarPuestoCommandHandler(_puestos, _catalogo, _empresas, alcance ?? Acotado(), _unitOfWork, _autorizacion)
            .Handle(new HabilitarPuestoCommand(clienteId, puestoId, habilitado, version), default);

    private Task<PuestosDto> LeerAsync(Guid? clienteId = null, IAlcanceDatosService? alcance = null)
    {
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.AddRange(_tipos.Tipos);
        return new ObtenerPuestosQueryHandler(_puestos, _catalogo, _empresas, tipos, alcance ?? Acotado(), _autorizacion)
            .Handle(new ObtenerPuestosQuery(clienteId), default);
    }

    private TipoDocumentoDominio TipoGuardado(string nombre = "Formación del puesto")
    {
        var tipo = new TipoDocumentoDominio(nombre, null, false, 0, AmbitoAplicacion.Trabajador);
        _tipos.Tipos.Add(tipo);
        return tipo;
    }

    private PuestoClienteEmpresarial PuestoGuardado(Guid clienteId, string nombre = "Montaje", params TipoDocumentoDominio[] tipos)
    {
        var puesto = new PuestoClienteEmpresarial(clienteId, nombre, null, tipos);
        _puestos.Agregar(puesto);
        return puesto;
    }

    [Fact]
    public async Task Crear_guarda_el_puesto_y_lo_deja_habilitado_en_un_solo_guardado()
    {
        var tipo = TipoGuardado();

        var resultado = await CrearAsync(_cliente.Id, new DatosPuesto("Montaje", "7121", [tipo.Id]));

        resultado.EsExitoso.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(1);
        var puesto = _puestos.Puestos.Should().ContainSingle().Which;
        puesto.Id.Should().Be(resultado.Valor);
        puesto.Documentos.Should().ContainSingle().Which.TipoDocumentoId.Should().Be(tipo.Id);
        _puestos.Habilitaciones.Should().ContainSingle()
            .Which.Should().Match<HabilitacionPuestoClienteEmpresarial>(h => h.PuestoPropioId == puesto.Id && h.Habilitado);
    }

    [Fact]
    public async Task Crear_fuera_de_la_cartera_responde_igual_que_un_Cliente_empresarial_inexistente()
    {
        var datos = new DatosPuesto("Montaje", null, []);

        (await CrearAsync(_otroCliente.Id, datos)).Error.Should().Be(PuestosErrores.ClienteNoEncontrado);
        (await CrearAsync(Guid.NewGuid(), datos, new AlcanceDatosServiceFalso())).Error.Should().Be(PuestosErrores.ClienteNoEncontrado);
        (await CrearAsync(_cliente.Id, datos, Portal())).Error.Should().Be(PuestosErrores.ClienteNoEncontrado);

        _puestos.Puestos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sin_la_capacidad_no_se_escribe_ni_se_lee_nada()
    {
        var puesto = PuestoGuardado(_cliente.Id);
        _autorizacion = new AutorizacionInboundSolo();
        var datos = new DatosPuesto("Otro nombre", null, []);

        (await CrearAsync(_cliente.Id, datos)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await EditarAsync(puesto.Id, datos, puesto.Version)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await HabilitarAsync(_cliente.Id, puesto.Id, true, null)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await LeerAsync()).Should().BeSameAs(PuestosDto.Vacio);

        puesto.Nombre.Should().Be("Montaje");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_rechaza_un_nombre_repetido_del_mismo_Cliente_y_un_documento_que_no_encuentra()
    {
        PuestoGuardado(_cliente.Id, "Montaje");
        PuestoGuardado(_otroCliente.Id, "Soldadura");

        (await CrearAsync(_cliente.Id, new DatosPuesto("Montaje", null, []))).Error.Should().Be(PuestosErrores.NombreDuplicado);
        (await CrearAsync(_cliente.Id, new DatosPuesto("Pintura", null, [Guid.NewGuid()])))
            .Error.Should().Be(PuestosErrores.TipoDocumentoNoEncontrado);
        _unitOfWork.VecesGuardado.Should().Be(0);

        (await CrearAsync(_cliente.Id, new DatosPuesto("Soldadura", null, []))).EsExitoso
            .Should().BeTrue("otro Cliente empresarial puede tener un puesto con ese nombre");
    }

    [Fact]
    public async Task Editar_exige_la_version_leida_y_la_cartera()
    {
        var tipo = TipoGuardado();
        var puesto = PuestoGuardado(_cliente.Id);
        var ajeno = PuestoGuardado(_otroCliente.Id, "Soldadura");
        var datos = new DatosPuesto("Montaje en altura", "7121", [tipo.Id]);

        (await EditarAsync(ajeno.Id, datos, ajeno.Version)).Error.Should().Be(PuestosErrores.NoEncontrado);
        (await EditarAsync(Guid.NewGuid(), datos, Guid.NewGuid())).Error.Should().Be(PuestosErrores.NoEncontrado);
        (await EditarAsync(puesto.Id, datos, Guid.NewGuid())).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _unitOfWork.VecesGuardado.Should().Be(0);
        ajeno.Nombre.Should().Be("Soldadura");

        (await EditarAsync(puesto.Id, datos, puesto.Version)).EsExitoso.Should().BeTrue();
        (puesto.Nombre, puesto.CodigoCno).Should().Be(("Montaje en altura", "7121"));
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Habilitar_un_puesto_comun_lo_guarda_para_ese_Cliente_y_no_toca_el_catalogo()
    {
        (await HabilitarAsync(_cliente.Id, _comun.Id, true, null)).EsExitoso.Should().BeTrue();

        var guardada = _puestos.Habilitaciones.Should().ContainSingle().Which;
        (guardada.ClienteEmpresarialId, guardada.PuestoCatalogoId, guardada.Habilitado).Should().Be((_cliente.Id, _comun.Id, true));
        _comun.Activo.Should().BeTrue();

        (await HabilitarAsync(_cliente.Id, _comun.Id, false, null)).Error.Codigo
            .Should().Be(ConcurrenciaOptimista.CodigoConflicto, "al leer no había ninguna y ahora sí: la puso otra persona");
        (await HabilitarAsync(_cliente.Id, _comun.Id, false, Guid.NewGuid())).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        guardada.Habilitado.Should().BeTrue();

        (await HabilitarAsync(_cliente.Id, _comun.Id, false, guardada.Version)).EsExitoso.Should().BeTrue();
        guardada.Habilitado.Should().BeFalse();
        _puestos.Habilitaciones.Should().ContainSingle("cambia la fila que hay, no añade otra");
    }

    [Fact]
    public async Task Habilitar_no_cruza_puestos_ni_carteras()
    {
        var ajeno = PuestoGuardado(_otroCliente.Id);
        var retirado = PuestoCatalogo.Nuevo("retirado", "Puesto retirado");
        retirado.Retirar();
        _catalogo.Puestos.Add(retirado);

        (await HabilitarAsync(_cliente.Id, ajeno.Id, true, null)).Error
            .Should().Be(PuestosErrores.NoEncontrado, "el puesto propio es de otro Cliente empresarial");
        (await HabilitarAsync(_otroCliente.Id, ajeno.Id, true, null)).Error.Should().Be(PuestosErrores.ClienteNoEncontrado);
        (await HabilitarAsync(_cliente.Id, retirado.Id, true, null)).Error.Should().Be(PuestosErrores.NoEncontrado);
        (await HabilitarAsync(_cliente.Id, _comun.Id, true, null, Portal())).Error.Should().Be(PuestosErrores.ClienteNoEncontrado);

        _puestos.Habilitaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task La_lectura_junta_propios_y_comunes_con_lo_habilitado_y_solo_ofrece_la_cartera()
    {
        var (uno, dos) = (TipoGuardado("Aptitud"), TipoGuardado("Formación"));
        var puesto = PuestoGuardado(_cliente.Id, "Montaje", dos, uno);
        PuestoGuardado(_otroCliente.Id, "De otra cartera");
        await HabilitarAsync(_cliente.Id, puesto.Id, true, null);

        var dto = await LeerAsync();

        dto.Clientes.Should().Equal(new ClienteDePuestosDto(_cliente.Id, _cliente.RazonSocial));
        dto.ClienteEmpresarialId.Should().Be(_cliente.Id);
        dto.PuedeGestionar.Should().BeTrue();
        dto.Puestos.Select(p => (p.Nombre, p.EsPropio, p.Habilitado)).Should().Equal(("Montaje", true, true), ("Puesto común", false, false));
        dto.Puestos[0].Documentos.Select(d => d.Nombre).Should().Equal("Aptitud", "Formación");
        dto.Puestos[0].Version.Should().Be(puesto.Version);
        dto.Puestos[1].VersionHabilitacion.Should().BeNull();

        puesto.Editar("Montaje", null, [uno]);
        (await LeerAsync()).Puestos[0].Documentos.Select(d => d.Nombre).Should().Equal("Aptitud");
    }

    [Fact]
    public async Task Para_pedir_solo_ofrece_tipos_de_Trabajador_sin_archivar_y_conserva_el_archivado_que_ya_se_pide()
    {
        var (vigente, archivado) = (TipoGuardado("Vigente"), TipoGuardado("Archivado"));
        _tipos.Tipos.Add(new TipoDocumentoDominio("De Empresa", null, false, 0, AmbitoAplicacion.Empresa));
        PuestoGuardado(_cliente.Id, "Montaje", archivado);
        archivado.Archivar(null);

        var dto = await LeerAsync();

        dto.TiposParaPedir.Should().Equal(new DocumentoDePuestoDto(vigente.Id, "Vigente"));
        dto.Puestos[0].Documentos.Should().Equal(new DocumentoDePuestoDto(archivado.Id, "Archivado"));
    }

    [Fact]
    public async Task La_lectura_de_un_Cliente_fuera_de_la_cartera_no_ensena_puestos()
    {
        PuestoGuardado(_otroCliente.Id, "De otra cartera");

        var ajeno = await LeerAsync(_otroCliente.Id);
        ajeno.ClienteEmpresarialId.Should().BeNull();
        ajeno.Puestos.Should().BeEmpty();
        ajeno.Clientes.Select(c => c.Id).Should().Equal(_cliente.Id);

        (await LeerAsync(alcance: Portal())).Should().BeSameAs(PuestosDto.Vacio);

        var total = await LeerAsync(alcance: new AlcanceDatosServiceFalso());
        total.ClienteEmpresarialId.Should().Be(_otroCliente.Id, "control positivo: con todo a la vista, el primero por nombre");
        total.Puestos.Should().Contain(p => p.Nombre == "De otra cartera");
    }

    [Fact]
    public async Task Quien_solo_puede_leer_ve_los_puestos_sin_poder_gestionarlos()
    {
        PuestoGuardado(_cliente.Id);
        _autorizacion = new AutorizacionInboundSolo(CapacidadInbound.LeerInbound);

        var dto = await LeerAsync();

        dto.PuedeGestionar.Should().BeFalse();
        dto.TiposParaPedir.Should().BeEmpty();
        dto.Puestos.Should().HaveCount(2);
    }

    [Fact]
    public void Los_validadores_exigen_nombre_ocupacion_valida_y_version()
    {
        var crear = new CrearPuestoCommandValidator();
        crear.Validate(new CrearPuestoCommand(_cliente.Id, new DatosPuesto("Montaje", null, []))).IsValid.Should().BeTrue();
        crear.Validate(new CrearPuestoCommand(Guid.Empty, new DatosPuesto("Montaje", null, []))).IsValid.Should().BeFalse();
        crear.Validate(new CrearPuestoCommand(_cliente.Id, new DatosPuesto("", null, []))).IsValid.Should().BeFalse();
        crear.Validate(new CrearPuestoCommand(_cliente.Id, new DatosPuesto("Montaje", "12", []))).IsValid.Should().BeFalse();
        crear.Validate(new CrearPuestoCommand(_cliente.Id, new DatosPuesto("Montaje", null,
            Enumerable.Range(0, DatosPuesto.MaximoDocumentos + 1).Select(_ => Guid.NewGuid()).ToList()))).IsValid.Should().BeFalse();

        new EditarPuestoCommandValidator().Validate(new EditarPuestoCommand(Guid.NewGuid(), new DatosPuesto("Montaje", null, []), Guid.Empty))
            .IsValid.Should().BeFalse("sin versión no hay control de concurrencia");
        new HabilitarPuestoCommandValidator().Validate(new HabilitarPuestoCommand(_cliente.Id, _comun.Id, true, Guid.Empty))
            .IsValid.Should().BeFalse();
    }

    private sealed class AutorizacionInboundSolo(params CapacidadInbound[] concedidas) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(concedidas.Contains(capacidad));
    }

    private sealed class RepositorioFalso : IPuestoClienteEmpresarialRepository, IPuestosClienteEmpresarialQueryContext
    {
        public List<PuestoClienteEmpresarial> Puestos { get; } = [];
        public List<HabilitacionPuestoClienteEmpresarial> Habilitaciones { get; } = [];

        public Task<PuestoClienteEmpresarial?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Puestos.FirstOrDefault(p => p.Id == id));

        public Task<bool> ExisteConNombreAsync(
            Guid clienteEmpresarialId, string nombre, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Puestos.Any(p => p.ClienteEmpresarialId == clienteEmpresarialId && p.Nombre == nombre.Trim() && p.Id != excluirId));

        public Task<HabilitacionPuestoClienteEmpresarial?> ObtenerHabilitacionAsync(
            Guid clienteEmpresarialId, Guid puestoId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Habilitaciones.FirstOrDefault(h =>
                h.ClienteEmpresarialId == clienteEmpresarialId && (h.PuestoPropioId ?? h.PuestoCatalogoId) == puestoId));

        public void Agregar(PuestoClienteEmpresarial puesto) => Puestos.Add(puesto);

        public void Agregar(HabilitacionPuestoClienteEmpresarial habilitacion) => Habilitaciones.Add(habilitacion);

        public IQueryable<PuestoClienteEmpresarial> PuestosClienteEmpresarial =>
            new TestAsyncQueryable<PuestoClienteEmpresarial>(Puestos.AsQueryable());

        public IQueryable<HabilitacionPuestoClienteEmpresarial> HabilitacionesPuestoClienteEmpresarial =>
            new TestAsyncQueryable<HabilitacionPuestoClienteEmpresarial>(Habilitaciones.AsQueryable());
    }
}
