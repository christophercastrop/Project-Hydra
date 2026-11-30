using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Tenants;

/// <summary>
/// Q25, PR-1 (§ 2.2 del diseño técnico): con la Asignación de Operación Inbound externa siempre del Tenant entero, el alcance de
/// datos con papel Inbound no trae una lista de Clientes empresariales recortada por la operación, y
/// <c>AlcanceEmpresasContratistas.IdsElegiblesAsync</c> no recorta por Cliente empresarial. Es una caracterización de la mitad
/// de Application, que no ejecuta código de la PR-1: dado el alcance del Tenant entero, en sus dos formas, no se pierde ninguna
/// Empresa contratista. La mitad de Infrastructure (qué lista devuelve <c>AlcanceDatosService</c> a cada perfil con papel
/// Inbound) es de la PR-3.
/// </summary>
public class OperacionInboundUniversalNoRecortaContratistasTests
{
    private static readonly DateOnly Inicio = new(2026, 3, 1);
    private static readonly Guid ClienteA = Guid.NewGuid();
    private static readonly Guid ClienteB = Guid.NewGuid();
    private static readonly Guid ContratistaDeA = Guid.NewGuid();
    private static readonly Guid ContratistaDeB = Guid.NewGuid();

    private sealed class UsuarioInbound : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(PapelActivo.Inbound);
    }

    private static Task<IReadOnlyList<Guid>?> ElegiblesAsync(IAlcanceDatosService alcance)
    {
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(ContratoAcceso.Crear(ClienteA, Guid.NewGuid(), ContratistaDeA, Inicio, null, null));
        contratos.ListaContratos.Add(ContratoAcceso.Crear(ClienteB, Guid.NewGuid(), ContratistaDeB, Inicio, null, null));
        return AlcanceEmpresasContratistas.IdsElegiblesAsync(alcance, new UsuarioInbound(), contratos.ContratosAcceso, default);
    }

    /// <summary>Acceso total (<c>SinRestriccion</c>): la lista de Clientes empresariales visibles es <c>null</c>.</summary>
    [Fact]
    public async Task Con_el_alcance_sin_restriccion_entran_las_Empresas_contratistas_de_todos_los_Clientes_empresariales()
    {
        var ids = await ElegiblesAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true, clienteIdsVisibles: null));

        ids.Should().BeEquivalentTo([ContratistaDeA, ContratistaDeB]);
    }

    /// <summary>Tenant entero por cartera: la lista explícita de todos los Clientes empresariales del Tenant.</summary>
    [Fact]
    public async Task Con_la_lista_de_todos_los_Clientes_empresariales_entran_las_Empresas_contratistas_de_todos()
    {
        var ids = await ElegiblesAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [ClienteA, ClienteB]));

        ids.Should().BeEquivalentTo([ContratistaDeA, ContratistaDeB]);
    }

    /// <summary>
    /// Control: el instrumento sí ve un recorte. Si la lista viniera acotada a un Cliente empresarial (lo que daría una
    /// Asignación de Operación Inbound acotada, que el dominio ya no construye), la Empresa contratista del otro se perdería.
    /// </summary>
    [Fact]
    public async Task Control_con_una_lista_acotada_a_un_Cliente_empresarial_si_recorta()
    {
        var ids = await ElegiblesAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [ClienteA]));

        ids.Should().BeEquivalentTo([ContratistaDeA]);
    }
}
