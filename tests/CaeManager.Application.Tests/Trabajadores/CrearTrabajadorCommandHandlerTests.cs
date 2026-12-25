using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Trabajadores.Commands.CrearTrabajador;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Trabajadores;

/// <summary>El documento de identidad ya registrado en un alta: activo, en la papelera o dado de alta a la vez.</summary>
public class CrearTrabajadorCommandHandlerTests
{
    private const string Documento = "12345678Z";
    private const string MensajeDuplicado = "Ya existe un trabajador con este DNI.";
    private const string MensajePapelera = "Ya existe un Trabajador con ese documento en la papelera. Un Administrador puede restaurarlo desde Auditoría.";

    private readonly Empresa _empresa = new("Montajes Getafe S.L.", null);
    private readonly TrabajadorRepositorioFalso _trabajadores = new();
    private readonly UnitOfWorkFalso _unidad = new();

    [Fact]
    public async Task Un_documento_libre_da_de_alta_al_Trabajador()
    {
        var resultado = await CrearAsync(Acotado(_empresa.Id));

        resultado.EsExitoso.Should().BeTrue();
        _trabajadores.Trabajadores.Should().ContainSingle(t => t.Dni == Documento);
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_documento_en_la_papelera_se_explica_a_quien_alcanza_el_Tenant_entero_con_o_sin_acceso_total(bool accesoTotal)
    {
        _trabajadores.DnisEnPapelera.Add(Documento);

        var resultado = await CrearAsync(
            accesoTotal ? new AlcanceDatosServiceFalso() : Acotado(_empresa.Id, tenantEntero: true), "12.345.678-z");

        resultado.Error.Codigo.Should().Be("Trabajador.DniDuplicado");
        resultado.Error.Mensaje.Should().Be(MensajePapelera);
        _trabajadores.Trabajadores.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_un_alcance_acotado_la_papelera_y_un_Trabajador_activo_dan_la_misma_respuesta()
    {
        _trabajadores.DnisEnPapelera.Add(Documento);
        var enPapelera = await CrearAsync(Acotado(_empresa.Id));

        _trabajadores.DnisEnPapelera.Clear();
        _trabajadores.Agregar(Trabajador.DeEmpresa(Guid.NewGuid(), "Otra", "Persona", Documento));
        var activo = await CrearAsync(Acotado(_empresa.Id));

        activo.Error.Mensaje.Should().Be(MensajeDuplicado);
        enPapelera.Error.Should().Be(activo.Error);
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Fuera_de_la_cartera_responde_como_una_Empresa_inexistente_sin_consultar_el_documento()
    {
        _trabajadores.DnisEnPapelera.Add(Documento);

        var resultado = await CrearAsync(Acotado(Guid.NewGuid()));

        resultado.Error.Codigo.Should().Be("Trabajador.EmpresaNoEncontrada");
        _trabajadores.DnisConsultadosEnPapelera.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true, MensajeDuplicado)] // la otra alta sigue activa
    [InlineData(true, true, MensajePapelera)]
    [InlineData(true, false, MensajeDuplicado)]
    public async Task Dos_altas_a_la_vez_dan_la_misma_respuesta_que_la_comprobacion_previa(
        bool enPapelera, bool tenantEntero, string mensaje)
    {
        _unidad.ExcepcionAlGuardar = new IdentidadDuplicadaException(IdentidadUnica.DocumentoTrabajador, new DbUpdateException());
        var consultas = 0;
        var trabajadores = new PapeleraQueCambia(_trabajadores, () => enPapelera && ++consultas > 1);

        var resultado = await CrearAsync(Acotado(_empresa.Id, tenantEntero), repositorio: trabajadores);

        resultado.Error.Codigo.Should().Be("Trabajador.DniDuplicado");
        resultado.Error.Mensaje.Should().Be(mensaje);
    }

    [Fact]
    public async Task Otro_fallo_al_guardar_no_se_convierte_en_documento_duplicado()
    {
        _unidad.ExcepcionAlGuardar = new DbUpdateException();

        await FluentActions.Awaiting(() => CrearAsync(new AlcanceDatosServiceFalso())).Should().ThrowAsync<DbUpdateException>();
    }

    private static AlcanceDatosServiceFalso Acotado(Guid empresaId, bool tenantEntero = false) =>
        new(tieneAccesoTotal: false, empresaIdsVisibles: [empresaId], alcanzaElTenantEntero: tenantEntero);

    private Task<Domain.Common.Result<Guid>> CrearAsync(
        AlcanceDatosServiceFalso alcance, string documento = Documento, ITrabajadorRepository? repositorio = null)
    {
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(_empresa);
        return new CrearTrabajadorCommandHandler(repositorio ?? _trabajadores, empresas,
                new Empresas.DelegacionEmpresaYOficioEmpresaTests.CatalogoFalso(), alcance, _unidad)
            .Handle(new CrearTrabajadorCommand(_empresa.Id, null, "Paula", "Campos", documento, null, null, null), CancellationToken.None);
    }

    /// <summary>El documento llega a la papelera entre la comprobación previa y el guardado.</summary>
    private sealed class PapeleraQueCambia(TrabajadorRepositorioFalso interior, Func<bool> enPapelera) : ITrabajadorRepository
    {
        public Task<Trabajador?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            interior.ObtenerPorIdAsync(id, cancellationToken);

        public Task<IReadOnlyList<Trabajador>> ListarConIdentidadActualizadosAsync(CancellationToken cancellationToken = default) =>
            interior.ListarConIdentidadActualizadosAsync(cancellationToken);

        public Task<bool> ExisteConDniAsync(string dni, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
            interior.ExisteConDniAsync(dni, excluirId, cancellationToken);

        public Task<IReadOnlySet<string>> ObtenerDnisEnPapeleraAsync(
            IReadOnlyCollection<string> dnis, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(enPapelera() ? dnis.ToHashSet() : new HashSet<string>());

        public void Agregar(Trabajador trabajador) => interior.Agregar(trabajador);
    }
}
