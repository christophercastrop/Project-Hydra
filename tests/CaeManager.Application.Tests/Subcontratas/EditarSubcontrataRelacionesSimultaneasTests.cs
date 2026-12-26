using CaeManager.Application.RelacionesEmpresariales;
using CaeManager.Application.Subcontratas.Commands.EditarSubcontrata;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Empresas;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Subcontratas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Subcontratas;

/// <summary>
/// Las Empresas propias y los Clientes empresariales de una Subcontrata que dos personas editan a la vez: guardar aplica lo que
/// cambió quien guarda y respeta lo que otra persona añadió o cerró después de abrirse el formulario.
/// </summary>
public class EditarSubcontrataRelacionesSimultaneasTests
{
    private readonly EmpresaRepositorioFalso _repo = new();
    private readonly Empresa _subcontrata = Empresa.CrearComoSubcontrata("Subcontrata de prueba", "B12345674", NivelServicioSubcontrata.Gestionada.ToString());
    private readonly Empresa _clienteNorte = Empresa.CrearComoCliente("Cliente empresarial Norte", "B10380194", false, null, null);
    private readonly Empresa _clienteSur = Empresa.CrearComoCliente("Cliente empresarial Sur", "B10380202", false, null, null);
    private readonly Empresa _empresaUno = new("Empresa propia Uno", "B10380293");
    private readonly Empresa _empresaDos = new("Empresa propia Dos", "B10380301");

    public EditarSubcontrataRelacionesSimultaneasTests() => _repo.Agregar(_subcontrata);

    [Fact]
    public async Task Lo_que_cerro_otra_persona_no_se_vuelve_a_vincular_por_seguir_marcado()
    {
        var relaciones = await GuardarAsync(
            Vigentes([_clienteNorte.Id], [_empresaUno.Id]),
            clientes: [_clienteNorte.Id, _clienteSur.Id], clientesMostrados: [_clienteNorte.Id, _clienteSur.Id],
            empresas: [_empresaUno.Id, _empresaDos.Id], empresasMostradas: [_empresaUno.Id, _empresaDos.Id]);

        relaciones.Clientes.Should().Equal(_clienteNorte.Id);
        relaciones.EmpresasPropias.Should().Equal(_empresaUno.Id);
    }

    [Fact]
    public async Task Lo_que_anadio_otra_persona_despues_de_abrir_el_formulario_sigue_vinculado()
    {
        var relaciones = await GuardarAsync(
            Vigentes([_clienteNorte.Id, _clienteSur.Id], [_empresaUno.Id, _empresaDos.Id]),
            clientes: [_clienteNorte.Id], clientesMostrados: [_clienteNorte.Id],
            empresas: [_empresaUno.Id], empresasMostradas: [_empresaUno.Id]);

        relaciones.Clientes.Should().BeEquivalentTo([_clienteNorte.Id, _clienteSur.Id]);
        relaciones.EmpresasPropias.Should().BeEquivalentTo([_empresaUno.Id, _empresaDos.Id]);
    }

    [Fact]
    public async Task Desmarcar_lo_que_se_mostraba_cierra_y_marcar_algo_nuevo_vincula()
    {
        var relaciones = await GuardarAsync(
            Vigentes([_clienteNorte.Id], [_empresaUno.Id]),
            clientes: [_clienteSur.Id], clientesMostrados: [_clienteNorte.Id],
            empresas: [_empresaDos.Id], empresasMostradas: [_empresaUno.Id]);

        relaciones.Clientes.Should().Equal(_clienteSur.Id);
        relaciones.EmpresasPropias.Should().Equal(_empresaDos.Id);
        relaciones.CandidatasAEnmarcar.Should().Equal([_empresaDos.Id], "la que se desmarca ya no enmarca y la que se añade sí");
    }

    [Fact]
    public async Task Una_Empresa_propia_que_cerro_otra_persona_no_enmarca_el_Cliente_empresarial_nuevo()
    {
        var relaciones = await GuardarAsync(
            Vigentes([], [_empresaUno.Id]),
            clientes: [_clienteNorte.Id], clientesMostrados: [],
            empresas: [_empresaUno.Id, _empresaDos.Id], empresasMostradas: [_empresaUno.Id, _empresaDos.Id]);

        relaciones.Clientes.Should().Equal(_clienteNorte.Id);
        relaciones.CandidatasAEnmarcar.Should().Equal(_empresaUno.Id);
    }

    [Fact]
    public async Task Lo_mostrado_que_ya_no_esta_en_la_cartera_no_se_da_de_baja()
    {
        var relaciones = await GuardarAsync(
            Vigentes([_clienteNorte.Id, _clienteSur.Id], [_empresaUno.Id, _empresaDos.Id]),
            clientes: [], clientesMostrados: [_clienteNorte.Id, _clienteSur.Id],
            empresas: [], empresasMostradas: [_empresaUno.Id, _empresaDos.Id],
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteNorte.Id],
                empresaIdsVisibles: [_empresaUno.Id], subcontrataIdsVisibles: [_subcontrata.Id]));

        relaciones.Clientes.Should().Equal(_clienteSur.Id);
        relaciones.EmpresasPropias.Should().Equal(_empresaDos.Id);
    }

    [Fact]
    public async Task Lo_mostrado_cuya_contraparte_se_elimino_no_impide_guardar_ni_se_vuelve_a_vincular()
    {
        var relaciones = Vigentes([_clienteNorte.Id], [_empresaUno.Id]);
        relaciones.Opacas = [_clienteSur.Id, _empresaDos.Id];

        await GuardarAsync(
            relaciones,
            clientes: [_clienteNorte.Id, _clienteSur.Id], clientesMostrados: [_clienteNorte.Id, _clienteSur.Id],
            empresas: [_empresaUno.Id, _empresaDos.Id], empresasMostradas: [_empresaUno.Id, _empresaDos.Id],
            eliminadas: [_clienteSur, _empresaDos]);

        relaciones.Clientes.Should().Equal(_clienteNorte.Id);
        relaciones.EmpresasPropias.Should().Equal(_empresaUno.Id);
    }

    [Fact]
    public async Task Con_Outbound_cerrado_se_guarda_aunque_otra_persona_cerrara_un_Cliente_empresarial_mostrado()
    {
        var relaciones = await GuardarAsync(
            Vigentes([_clienteNorte.Id], [_empresaUno.Id]),
            clientes: [_clienteNorte.Id, _clienteSur.Id], clientesMostrados: [_clienteNorte.Id, _clienteSur.Id],
            empresas: [_empresaUno.Id], empresasMostradas: [_empresaUno.Id],
            outbound: OutboundCerradoTenantTecFijo.Cerrado());

        relaciones.Clientes.Should().Equal(_clienteNorte.Id);
    }

    private RelacionesEnMemoria Vigentes(Guid[] clientes, Guid[] empresasPropias) =>
        new(clientes, empresasPropias) { EsCliente = id => id == _clienteNorte.Id || id == _clienteSur.Id };

    private async Task<RelacionesEnMemoria> GuardarAsync(
        RelacionesEnMemoria relaciones, Guid[] clientes, Guid[] clientesMostrados, Guid[] empresas, Guid[] empresasMostradas,
        AlcanceDatosServiceFalso? alcance = null, Empresa[]? eliminadas = null, OutboundCerradoTenantTecFijo? outbound = null)
    {
        var contexto = new Documentos.EmpresasQueryContextFalso();
        contexto.ListaEmpresas.AddRange(new[] { _subcontrata, _clienteNorte, _clienteSur, _empresaUno, _empresaDos }.Except(eliminadas ?? []));

        var resultado = await new EditarSubcontrataCommandHandler(_repo, relaciones, contexto, new SinOperacionViva(),
                alcance ?? new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), new TenantActualFijo(Guid.NewGuid()),
                outbound ?? OutboundCerradoTenantTecFijo.Abierto(), new UsoCifEmpresaContratistaEnMemoria())
            .Handle(new EditarSubcontrataCommand(_subcontrata.Id, "Subcontrata de prueba", "B12345674", clientes, empresas,
                _subcontrata.Version, clientesMostrados, empresasMostradas), default);

        resultado.EsExitoso.Should().BeTrue();
        return relaciones;
    }

    private sealed class SinOperacionViva : IGuardDeCierreDeArista
    {
        public Task<bool> TieneOperacionVivaAsync(Guid proveedoraId, Guid clienteId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    /// <summary>Las relaciones vigentes de la Subcontrata, por eje. Un alta cae en el eje que le toca por el papel de la contraparte.</summary>
    private sealed class RelacionesEnMemoria(IEnumerable<Guid> clientes, IEnumerable<Guid> empresasPropias) : IRelacionEmpresarialRepository
    {
        public HashSet<Guid> Clientes { get; } = [.. clientes];
        public HashSet<Guid> EmpresasPropias { get; } = [.. empresasPropias];
        public IReadOnlyCollection<Guid> CandidatasAEnmarcar { get; private set; } = [];
        public IReadOnlyList<Guid> Opacas { get; set; } = [];
        public required Func<Guid, bool> EsCliente { get; init; }

        private HashSet<Guid> Eje(Guid contraparteId) => EsCliente(contraparteId) ? Clientes : EmpresasPropias;

        public Task<ContrapartesVigentes> ObtenerContrapartesVigentesAsync(Guid proveedoraId, CancellationToken cancellationToken = default) => Task.FromResult(new ContrapartesVigentes([.. Clientes], [.. EmpresasPropias], Opacas));
        public Task<bool> AgregarSiNoVigenteAsync(Guid proveedoraId, Guid clienteId, DateTime ahora, Guid? enmarcadaEnId = null, CancellationToken cancellationToken = default) => Task.FromResult(Eje(clienteId).Add(clienteId));
        public Task<bool> CerrarVigenteAsync(Guid proveedoraId, Guid clienteId, DateTime ahora, CancellationToken cancellationToken = default) => Task.FromResult(Eje(clienteId).Remove(clienteId));

        public Task<Guid?> ObtenerCandidatoUnicoParaEnmarcarAsync(IReadOnlyCollection<Guid> empresaIdsCandidatas, Guid clienteId, CancellationToken cancellationToken = default)
        {
            CandidatasAEnmarcar = empresaIdsCandidatas;
            return Task.FromResult<Guid?>(null);
        }

        public void Agregar(RelacionEmpresarial relacion) => throw new NotSupportedException();
        public Task<RelacionEmpresarial?> ObtenerVigentePorParAsync(Guid proveedoraId, Guid clienteId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CreariaUnCicloAsync(Guid relacionId, Guid propuestaEnmarcadaEnId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
