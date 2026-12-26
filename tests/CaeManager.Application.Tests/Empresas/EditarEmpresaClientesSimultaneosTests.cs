using CaeManager.Application.Empresas.Commands.EditarEmpresa;
using CaeManager.Application.RelacionesEmpresariales;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Empresas;

/// <summary>
/// Los Clientes empresariales de una Empresa que dos personas editan a la vez: guardar aplica lo que cambió quien guarda y respeta
/// lo que otra persona añadió o cerró después de abrirse el formulario.
/// </summary>
public class EditarEmpresaClientesSimultaneosTests
{
    private readonly EmpresaRepositorioFalso _repo = new();
    private readonly Empresa _empresa = new("Empresa de prueba", "B12345674");
    private readonly Empresa _norte = Empresa.CrearComoCliente("Cliente empresarial Norte", "B10380194", false, null, null);
    private readonly Empresa _sur = Empresa.CrearComoCliente("Cliente empresarial Sur", "B10380202", false, null, null);

    public EditarEmpresaClientesSimultaneosTests() => _repo.Agregar(_empresa);

    [Fact]
    public async Task El_que_anadio_otra_persona_despues_de_abrir_el_formulario_sigue_vinculado()
    {
        var relaciones = await GuardarAsync(vigentes: [_norte.Id, _sur.Id], marcados: [_norte.Id], mostrados: [_norte.Id]);

        relaciones.Vigentes.Should().BeEquivalentTo([_norte.Id, _sur.Id]);
    }

    [Fact]
    public async Task El_que_cerro_otra_persona_no_se_vuelve_a_vincular_por_seguir_marcado()
    {
        var relaciones = await GuardarAsync(vigentes: [_norte.Id], marcados: [_norte.Id, _sur.Id], mostrados: [_norte.Id, _sur.Id]);

        relaciones.Vigentes.Should().Equal(_norte.Id);
    }

    [Fact]
    public async Task Desmarcar_uno_que_se_mostraba_cierra_y_marcar_uno_nuevo_vincula()
    {
        var relaciones = await GuardarAsync(vigentes: [_norte.Id], marcados: [_sur.Id], mostrados: [_norte.Id]);

        relaciones.Vigentes.Should().Equal(_sur.Id);
    }

    [Fact]
    public async Task Sin_decir_que_se_mostro_solo_se_anade()
    {
        var relaciones = await GuardarAsync(vigentes: [_norte.Id], marcados: [_sur.Id], mostrados: null);

        relaciones.Vigentes.Should().BeEquivalentTo([_norte.Id, _sur.Id]);
    }

    /// <summary>
    /// Se enseñó marcado, pero al guardar ya no está en la Asignación de Cartera de quien edita: que falte no es una baja suya.
    /// </summary>
    [Fact]
    public async Task El_que_salio_de_la_cartera_con_el_formulario_abierto_no_se_cierra()
    {
        var relaciones = await GuardarAsync(
            vigentes: [_norte.Id, _sur.Id], marcados: [], mostrados: [_norte.Id, _sur.Id], cartera: [_norte.Id]);

        relaciones.Vigentes.Should().Equal(_sur.Id);
    }

    private async Task<RelacionesEnMemoria> GuardarAsync(
        Guid[] vigentes, Guid[] marcados, Guid[]? mostrados, Guid[]? cartera = null)
    {
        var relaciones = new RelacionesEnMemoria(vigentes);
        var contexto = new Documentos.EmpresasQueryContextFalso();
        contexto.ListaEmpresas.AddRange([_empresa, _norte, _sur]);

        var resultado = await new EditarEmpresaCommandHandler(_repo, relaciones, contexto, new SinOperacionViva(),
                cartera is null ? new AlcanceDatosServiceFalso() : new AlcanceDatosServiceFalso(
                    tieneAccesoTotal: false, clienteIdsVisibles: cartera, empresaIdsVisibles: [_empresa.Id]),
                new UnitOfWorkFalso(), new TenantActualFijo(Guid.NewGuid()),
                OutboundCerradoTenantTecFijo.Abierto(), new UsoCifEmpresaContratistaEnMemoria())
            .Handle(new EditarEmpresaCommand(_empresa.Id, "Empresa de prueba", "B12345674", marcados,
                Version: _empresa.Version, ClientesEmpresarialesMostrados: mostrados), default);

        resultado.EsExitoso.Should().BeTrue();
        return relaciones;
    }

    private sealed class SinOperacionViva : IGuardDeCierreDeArista
    {
        public Task<bool> TieneOperacionVivaAsync(Guid proveedoraId, Guid clienteId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class RelacionesEnMemoria(IEnumerable<Guid> vigentes) : IRelacionEmpresarialRepository
    {
        public HashSet<Guid> Vigentes { get; } = [.. vigentes];

        public Task<ContrapartesVigentes> ObtenerContrapartesVigentesAsync(Guid proveedoraId, CancellationToken cancellationToken = default) => Task.FromResult(new ContrapartesVigentes([.. Vigentes], [], []));
        public Task<bool> AgregarSiNoVigenteAsync(Guid proveedoraId, Guid clienteId, DateTime ahora, Guid? enmarcadaEnId = null, CancellationToken cancellationToken = default) => Task.FromResult(Vigentes.Add(clienteId));
        public Task<bool> CerrarVigenteAsync(Guid proveedoraId, Guid clienteId, DateTime ahora, CancellationToken cancellationToken = default) => Task.FromResult(Vigentes.Remove(clienteId));
        public void Agregar(RelacionEmpresarial relacion) => throw new NotSupportedException();
        public Task<RelacionEmpresarial?> ObtenerVigentePorParAsync(Guid proveedoraId, Guid clienteId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Guid?> ObtenerCandidatoUnicoParaEnmarcarAsync(IReadOnlyCollection<Guid> empresaIdsCandidatas, Guid clienteId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CreariaUnCicloAsync(Guid relacionId, Guid propuestaEnmarcadaEnId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
