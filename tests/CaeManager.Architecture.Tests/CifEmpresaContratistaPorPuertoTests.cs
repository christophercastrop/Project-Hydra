using System.Reflection;
using CaeManager.Application.Clientes.Commands.EditarCliente;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Empresas.Commands.EditarEmpresa;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionMaestra;
using CaeManager.Application.Subcontratas.Commands.EditarSubcontrata;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Domain.Empresas;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// DECISION_LOG 2026-12-05: <c>EditarEmpresaCommand</c>, <c>EditarClienteCommand</c> y <c>EditarSubcontrataCommand</c>
/// rechazan cambiar el CIF de la Empresa contratista de un contrato de acceso vinculado y no finalizado, y lo preguntan por
/// el puerto del Núcleo <c>IUsoCifEmpresaContratista</c>, que implementa Inbound. Fija que Empresas sigue sin conocer Inbound: ningún tipo de <c>Application.Empresas</c> referencia
/// un tipo de Inbound, y la implementación es de Inbound y depende del puerto, no al revés. Lo mide en el IL con
/// <see cref="MedicionDeSrc"/>, el mismo instrumento que <see cref="DependenciasEntreModulosTests"/>.
/// </summary>
public class CifEmpresaContratistaPorPuertoTests
{
    private const string Puerto = "Application.Empresas.IUsoCifEmpresaContratista";
    private const string Handler = "Application.Empresas.Commands.EditarEmpresa.EditarEmpresaCommandHandler";
    private const string Implementacion = "Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase";

    [Fact]
    public void Application_Empresas_no_referencia_ningun_tipo_de_Inbound()
    {
        var aristas = MedicionDeSrc.Valor.Aristas;

        // Control positivo: el puerto y el handler se miden como Núcleo; si cambiaran de nombre, el test lo diría.
        aristas.OrigenesDe(Modulo.Nucleo).Should().Contain([Puerto, Handler]);
        aristas.De(Modulo.Nucleo, Modulo.Inbound).Keys
            .Where(origen => origen.StartsWith("Application.Empresas.", StringComparison.Ordinal))
            .Should().BeEmpty("Empresas pregunta por el puerto del Núcleo; no conoce a Inbound");
    }

    /// <summary>
    /// Los únicos que escriben el CIF de una Empresa ya existente: los métodos del dominio que lo reescriben
    /// (<see cref="Empresa.Actualizar"/>, <see cref="Empresa.ActualizarComoCliente"/> y
    /// <see cref="Empresa.ActualizarComoSubcontrata"/>) se llaman solo desde los tres comandos de edición, que pasan por la
    /// guarda, y desde las dos importaciones, que reescriben el CIF con el que encontraron la Empresa. Un escritor nuevo
    /// tiene que pasar por la guarda o quedar declarado aquí con su motivo. Mismo instrumento que
    /// <see cref="UnicosLlamantesDeVincularTenantContratistaTests"/>, que lleva los controles negativos del grafo; no ve
    /// una llamada por reflexión ni qué CIF se pasa.
    /// </summary>
    [Fact]
    public void Solo_los_tres_comandos_de_edicion_y_las_dos_importaciones_reescriben_el_CIF_de_una_Empresa()
    {
        var grafo = new GrafoDeLlamadasIl(Produccion);
        var escritores = new[]
        {
            typeof(Empresa).GetMethod(nameof(Empresa.Actualizar))!,
            typeof(Empresa).GetMethod(nameof(Empresa.ActualizarComoCliente))!,
            typeof(Empresa).GetMethod(nameof(Empresa.ActualizarComoSubcontrata))!,
        };

        escritores.SelectMany(grafo.QueReferencian).Select(m => Exterior(m.DeclaringType!)).Distinct()
            .Should().BeEquivalentTo(
                [.. ComandosDeEdicion, typeof(EjecutarImportacionCombinadaCommandHandler), typeof(EjecutarImportacionMaestraCommandHandler)],
                "un escritor nuevo del CIF de una Empresa podría cambiar el de una Empresa contratista con un contrato de " +
                "acceso vinculado sin pasar por IUsoCifEmpresaContratista; si es legítimo, se revisa aquí");
        string.Join("\n", grafo.Irresolubles.Select(i => $"{i.Modulo.Assembly.GetName().Name}: {i.Detalle}"))
            .Should().BeEmpty("una arista perdida esconde un escritor");
    }

    [Fact]
    public void Los_tres_comandos_de_edicion_reciben_el_puerto_y_pasan_por_la_guarda()
    {
        var grafo = new GrafoDeLlamadasIl(Produccion);
        var guarda = typeof(DuplicadosEmpresa).GetMethod(nameof(DuplicadosEmpresa.EscribirConGuardaDeCifAsync))!;

        grafo.QueReferencian(guarda).Select(m => Exterior(m.DeclaringType!)).Distinct()
            .Should().BeEquivalentTo(ComandosDeEdicion);
        foreach (var handler in ComandosDeEdicion)
            handler.GetConstructors().Single().GetParameters().Select(p => p.ParameterType)
                .Should().Contain(typeof(IUsoCifEmpresaContratista), $"{handler.Name} pregunta al puerto del Núcleo");
    }

    private static readonly Type[] ComandosDeEdicion =
    [
        typeof(EditarEmpresaCommandHandler),
        typeof(EditarClienteCommandHandler),
        typeof(EditarSubcontrataCommandHandler),
    ];

    private static Assembly[] Produccion =>
    [
        typeof(ICommand).Assembly,
        typeof(Empresa).Assembly,
        typeof(CaeManager.Infrastructure.Persistence.CaeManagerDbContext).Assembly,
        ReflexionArquitecturaHelper.CargarAssembly("CaeManager.Web"),
    ];

    // Los tipos que genera el compilador (máquinas de estado, clausuras) se cuentan como su tipo exterior.
    private static Type Exterior(Type tipo)
    {
        while (tipo.DeclaringType is not null)
            tipo = tipo.DeclaringType;
        return tipo;
    }

    [Fact]
    public void La_implementacion_del_puerto_es_de_Inbound_y_depende_del_Nucleo()
    {
        var aristas = MedicionDeSrc.Valor.Aristas;

        aristas.OrigenesDe(Modulo.Inbound).Should().Contain(Implementacion);
        aristas.De(Modulo.Inbound, Modulo.Nucleo).Should().ContainKey(Implementacion)
            .WhoseValue.Should().Contain(Puerto);
    }
}
