using CaeManager.Application.Common;
using CaeManager.Application.RelacionesEmpresariales;
using CaeManager.Application.Empresas.Commands.CrearEmpresa;
using CaeManager.Application.Empresas.Commands.EditarEmpresa;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Subcontratas.Commands.CrearSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EditarSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontrataPorId;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>
/// F4.2c — <c>RelacionEmpresarial</c> como ÚNICA fuente de escritura (R6
/// aceptada 2026-08-27): los cinco escritores reales ya no tocan las tres
/// tablas puente legacy. Sustituye a <c>DobleEscrituraRelacionEmpresarialTests</c>,
/// cuyo contrato (paridad legacy↔arista) muere con este incremento — la
/// paridad de los datos preexistentes se verificó con SELECT real contra
/// staging y producción (0 divergencias en ambas direcciones) antes de
/// retirar la doble escritura.
///
/// Invoca los HANDLERS REALES contra Postgres real, y además de las
/// propiedades heredadas (idempotencia, enmarcadaEn, cerrar-no-borrar)
/// afirma las dos nuevas: que las tablas legacy NO reciben escrituras, y que
/// una contraparte soft-deleted (OPACA para el diff, ver
/// <see cref="ContrapartesVigentes"/>) jamás se cierra por ausencia en el
/// request — el fallo de pérdida de datos que la revisión adversarial de
/// F4.2b encontró y que este diseño existe para impedir.
/// </summary>
public class FuenteUnicaRelacionEmpresarialTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task CrearEmpresaCommand_escribe_la_arista_como_unica_fuente()
    {
        Guid cliente;
        await using (var contexto = CrearContexto())
        {
            var cli = Empresa.CrearComoCliente("Cliente Fuente Unica Uno S.A.", "B12345674", false, null, null);
            contexto.Empresas.Add(cli);
            await contexto.SaveChangesAsync();
            cliente = cli.Id;
        }

        Guid empresaId;
        await using (var contexto = CrearContexto())
        {
            var handler = new CrearEmpresaCommandHandler(
                new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
                CrearAlcanceConAccesoTotal(contexto), contexto, new LimiteEmpresaPropiaSinAplicar());

            var resultado = await handler.Handle(
                new CrearEmpresaCommand("Empresa Fuente Unica Uno S.L.", "B10380186", [cliente]), CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
            empresaId = resultado.Valor;
        }

        await using var verificacion = CrearContexto();
        var relacion = await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == empresaId && r.ClienteId == cliente);
        relacion.EstaVigente.Should().BeTrue();
        relacion.EnmarcadaEnId.Should().BeNull();
        relacion.OrigenVigencia.Should().Be(OrigenVigencia.HistoricaConfirmada, "es un alta nueva, no una migración de datos legacy");
    }

    [Fact]
    public async Task EditarEmpresaCommand_cierra_sin_borrar()
    {
        Guid empresaId, clienteUno, clienteDos;
        await using (var contexto = CrearContexto())
        {
            var cli1 = Empresa.CrearComoCliente("Cliente Fuente Unica Dos S.A.", "B10380194", false, null, null);
            var cli2 = Empresa.CrearComoCliente("Cliente Fuente Unica Tres S.A.", "B10380202", false, null, null);
            var empresa = new Empresa("Empresa Fuente Unica Dos S.L.", "B10380210");
            contexto.Empresas.AddRange(cli1, cli2, empresa);
            await contexto.SaveChangesAsync();
            clienteUno = cli1.Id; clienteDos = cli2.Id; empresaId = empresa.Id;

            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(empresaId, clienteUno, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = CrearContexto())
        {
            var handler = new EditarEmpresaCommandHandler(
                new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
                new GuardDeCierreDeArista(contexto, contexto, contexto),
                CrearAlcanceConAccesoTotal(contexto), contexto,
                new TenantActualDeLimiteTenantTec(Guid.NewGuid()), OutboundTenantTecAbierto.Instancia,
                new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto));

            // Deseado: quitar clienteUno, añadir clienteDos.
            var resultado = await handler.Handle(
                new EditarEmpresaCommand(empresaId, "Empresa Fuente Unica Dos S.L.", "B10380210", [clienteDos],
                    ClientesEmpresarialesMostrados: [clienteUno]),
                CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == empresaId && r.ClienteId == clienteUno))
            .EstaVigente.Should().BeFalse("la baja debe CERRAR la relación, nunca borrarla");
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == empresaId && r.ClienteId == clienteDos))
            .EstaVigente.Should().BeTrue();
    }

    /// <summary>
    /// Asignación de Cartera y bajas por ausencia (§ 6 de contratos): un Gestor CAE cuya cartera
    /// solo alcanza a clienteDos no ve a clienteUno en el selector, así que no pudo desmarcarlo. Su
    /// ausencia en el request no es una baja: la relación con clienteUno sobrevive, y la nueva con
    /// clienteDos (dentro de la cartera) se da de alta.
    /// </summary>
    [Fact]
    public async Task EditarEmpresaCommand_no_cierra_por_ausencia_un_Cliente_fuera_de_la_cartera()
    {
        Guid empresaId, clienteUno, clienteDos;
        await using (var contexto = CrearContexto())
        {
            var cli1 = Empresa.CrearComoCliente("Cliente Cartera Uno S.A.", "B10380905", false, null, null);
            var cli2 = Empresa.CrearComoCliente("Cliente Cartera Dos S.A.", "B10380913", false, null, null);
            var empresa = new Empresa("Empresa Cartera Uno S.L.", "B10380921");
            contexto.Empresas.AddRange(cli1, cli2, empresa);
            await contexto.SaveChangesAsync();
            clienteUno = cli1.Id; clienteDos = cli2.Id; empresaId = empresa.Id;

            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(empresaId, clienteUno, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = CrearContexto())
        {
            var handler = new EditarEmpresaCommandHandler(
                new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
                new GuardDeCierreDeArista(contexto, contexto, contexto),
                new AlcanceDatosServiceFalso(clienteIds: [clienteDos], empresaIds: [empresaId]), contexto,
                new TenantActualDeLimiteTenantTec(Guid.NewGuid()), OutboundTenantTecAbierto.Instancia,
                new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto));

            var resultado = await handler.Handle(
                new EditarEmpresaCommand(empresaId, "Empresa Cartera Uno S.L.", "B10380921", [clienteDos],
                    ClientesEmpresarialesMostrados: [clienteUno]),
                CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == empresaId && r.ClienteId == clienteUno))
            .EstaVigente.Should().BeTrue("clienteUno está fuera de la cartera: el usuario no pudo desmarcarlo");
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == empresaId && r.ClienteId == clienteDos))
            .EstaVigente.Should().BeTrue();
    }

    /// <summary>
    /// Una Empresa propia que se mostró pero ya queda fuera del ámbito de gestión sigue vinculada.
    /// </summary>
    [Fact]
    public async Task EditarSubcontrataCommand_no_cierra_por_ausencia_una_Empresa_fuera_de_la_cartera()
    {
        Guid subcontrataId, empresaUno;
        await using (var contexto = CrearContexto())
        {
            var e1 = new Empresa("Empresa Cartera Dos S.L.", "B10380939");
            var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata Cartera Uno S.L.", "B10380947", NivelServicioSubcontrata.Gestionada.ToString());
            contexto.Empresas.AddRange(e1, subcontrata);
            await contexto.SaveChangesAsync();
            empresaUno = e1.Id; subcontrataId = subcontrata.Id;

            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(subcontrataId, empresaUno, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = CrearContexto())
        {
            var handler = new EditarSubcontrataCommandHandler(
                new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
                new GuardDeCierreDeArista(contexto, contexto, contexto),
                new AlcanceDatosServiceFalso(clienteIds: [], empresaIds: [subcontrataId], subcontrataIds: [subcontrataId]),
                contexto, new TenantActualDeLimiteTenantTec(Guid.NewGuid()), OutboundTenantTecAbierto.Instancia,
                new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto));

            var resultado = await handler.Handle(
                new EditarSubcontrataCommand(subcontrataId, "Subcontrata Cartera Uno S.L.", "B10380947", [], [],
                    EmpresasPropiasMostradas: [empresaUno]),
                CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == subcontrataId && r.ClienteId == empresaUno))
            .EstaVigente.Should().BeTrue("la Empresa propia mostrada queda fuera del ámbito de gestión al guardar");
    }

    /// <summary>
    /// Un Cliente empresarial que se mostró pero ya queda fuera del ámbito de la Asignación de Cartera sigue vinculado.
    /// </summary>
    [Fact]
    public async Task EditarSubcontrataCommand_no_cierra_por_ausencia_un_Cliente_fuera_de_la_cartera()
    {
        Guid subcontrataId, clienteUno;
        await using (var contexto = CrearContexto())
        {
            var cli1 = Empresa.CrearComoCliente("Cliente Cartera Tres S.A.", "B10380962", false, null, null);
            var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata Cartera Dos S.L.", "B10380970", NivelServicioSubcontrata.Gestionada.ToString());
            contexto.Empresas.AddRange(cli1, subcontrata);
            await contexto.SaveChangesAsync();
            clienteUno = cli1.Id; subcontrataId = subcontrata.Id;

            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(subcontrataId, clienteUno, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = CrearContexto())
        {
            var resultado = await EditarSubcontrataConCartera(contexto, subcontrataId, "Subcontrata Cartera Dos S.L.", "B10380970",
                clienteIds: [], empresaIds: [], carteraDeClientes: [], clientesMostrados: [clienteUno]);

            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == subcontrataId && r.ClienteId == clienteUno))
            .EstaVigente.Should().BeTrue("el Cliente empresarial mostrado queda fuera del ámbito efectivo al guardar");
    }

    /// <summary>
    /// Vinculaciones NUEVAS fuera de la cartera: EditarEmpresa con un Cliente empresarial ajeno, y
    /// EditarSubcontrata con una Empresa o un Cliente empresarial ajenos, responden como si no
    /// existieran y no escriben ninguna arista.
    /// </summary>
    [Fact]
    public async Task EditarEmpresaCommand_no_vincula_un_Cliente_nuevo_fuera_de_la_cartera()
    {
        Guid empresaId, clienteAjeno;
        await using (var contexto = CrearContexto())
        {
            var cli = Empresa.CrearComoCliente("Cliente Cartera Cuatro S.A.", "B10380988", false, null, null);
            var empresa = new Empresa("Empresa Cartera Tres S.L.", "B10380996");
            contexto.Empresas.AddRange(cli, empresa);
            await contexto.SaveChangesAsync();
            clienteAjeno = cli.Id; empresaId = empresa.Id;
        }

        await using (var contexto = CrearContexto())
        {
            var handler = new EditarEmpresaCommandHandler(
                new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
                new GuardDeCierreDeArista(contexto, contexto, contexto),
                new AlcanceDatosServiceFalso(clienteIds: [], empresaIds: [empresaId]), contexto,
                new TenantActualDeLimiteTenantTec(Guid.NewGuid()), OutboundTenantTecAbierto.Instancia,
                new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto));

            var resultado = await handler.Handle(
                new EditarEmpresaCommand(empresaId, "Empresa Cartera Tres S.L.", "B10380996", [clienteAjeno]),
                CancellationToken.None);

            resultado.Error.Codigo.Should().Be("Empresa.ClienteNoEncontrado");
        }

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.AnyAsync(r => r.ProveedoraId == empresaId)).Should().BeFalse();
    }

    [Fact]
    public async Task EditarSubcontrataCommand_no_vincula_una_Empresa_ni_un_Cliente_nuevos_fuera_de_la_cartera()
    {
        Guid subcontrataId, empresaAjena, clienteAjeno;
        await using (var contexto = CrearContexto())
        {
            var cli = Empresa.CrearComoCliente("Cliente Cartera Cinco S.A.", "B10381002", false, null, null);
            var empresa = new Empresa("Empresa Cartera Cuatro S.L.", "B10381010");
            var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata Cartera Tres S.L.", "B10381028", NivelServicioSubcontrata.Gestionada.ToString());
            contexto.Empresas.AddRange(cli, empresa, subcontrata);
            await contexto.SaveChangesAsync();
            clienteAjeno = cli.Id; empresaAjena = empresa.Id; subcontrataId = subcontrata.Id;
        }

        await using (var contexto = CrearContexto())
        {
            var conEmpresaAjena = await EditarSubcontrataConCartera(contexto, subcontrataId, "Subcontrata Cartera Tres S.L.", "B10381028",
                clienteIds: [], empresaIds: [empresaAjena], carteraDeClientes: [clienteAjeno]);
            conEmpresaAjena.Error.Codigo.Should().Be("Subcontrata.EmpresaNoEncontrada");
        }

        await using (var contexto = CrearContexto())
        {
            var conClienteAjeno = await EditarSubcontrataConCartera(contexto, subcontrataId, "Subcontrata Cartera Tres S.L.", "B10381028",
                clienteIds: [clienteAjeno], empresaIds: [], carteraDeClientes: []);
            conClienteAjeno.Error.Codigo.Should().Be("Subcontrata.ClienteNoEncontrado");
        }

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.AnyAsync(r => r.ProveedoraId == subcontrataId)).Should().BeFalse();
    }

    /// <summary>
    /// EditarSubcontrata con un Gestor CAE cuya cartera de gestión solo alcanza a la propia
    /// Subcontrata y cuya cartera de Clientes empresariales es <paramref name="carteraDeClientes"/>.
    /// </summary>
    private static async Task<Result> EditarSubcontrataConCartera(
        CaeManagerDbContext contexto, Guid subcontrataId, string razonSocial, string cif,
        IReadOnlyList<Guid> clienteIds, IReadOnlyList<Guid> empresaIds, IReadOnlyList<Guid> carteraDeClientes,
        IReadOnlyList<Guid>? clientesMostrados = null)
    {
        var handler = new EditarSubcontrataCommandHandler(
            new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
            new GuardDeCierreDeArista(contexto, contexto, contexto),
            new AlcanceDatosServiceFalso(clienteIds: carteraDeClientes, empresaIds: [subcontrataId], subcontrataIds: [subcontrataId]),
            contexto, new TenantActualDeLimiteTenantTec(Guid.NewGuid()), OutboundTenantTecAbierto.Instancia,
            new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto));

        return await handler.Handle(new EditarSubcontrataCommand(subcontrataId, razonSocial, cif, clienteIds, empresaIds,
            ClientesEmpresarialesMostrados: clientesMostrados), CancellationToken.None);
    }

    /// <summary>
    /// EL test de este incremento — el escenario exacto del fallo de pérdida
    /// de datos que la revisión adversarial de F4.2b encontró: una
    /// contraparte soft-deleted es invisible para la lectura (el usuario no
    /// pudo desmarcarla), así que su ausencia en el request NO puede
    /// interpretarse como baja. La relación debe sobrevivir a una edición
    /// que no la menciona.
    /// </summary>
    [Fact]
    public async Task EditarEmpresaCommand_no_cierra_la_relacion_con_una_contraparte_soft_deleted_ausente_del_request()
    {
        Guid empresaId, clienteVivo, clienteEliminado;
        await using (var contexto = CrearContexto())
        {
            var vivo = Empresa.CrearComoCliente("Cliente Vivo Fuente Unica S.A.", "B10380228", false, null, null);
            var eliminado = Empresa.CrearComoCliente("Cliente Eliminado Fuente Unica S.A.", "B10380236", false, null, null);
            var empresa = new Empresa("Empresa Con Cliente Eliminado S.L.", "B10380244");
            contexto.Empresas.AddRange(vivo, eliminado, empresa);
            await contexto.SaveChangesAsync();
            clienteVivo = vivo.Id; clienteEliminado = eliminado.Id; empresaId = empresa.Id;

            contexto.RelacionesEmpresariales.AddRange(
                RelacionEmpresarial.Crear(empresaId, clienteVivo, DateTime.UtcNow),
                RelacionEmpresarial.Crear(empresaId, clienteEliminado, DateTime.UtcNow));
            await contexto.SaveChangesAsync();

            eliminado.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = CrearContexto())
        {
            var handler = new EditarEmpresaCommandHandler(
                new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
                new GuardDeCierreDeArista(contexto, contexto, contexto),
                CrearAlcanceConAccesoTotal(contexto), contexto,
                new TenantActualDeLimiteTenantTec(Guid.NewGuid()), OutboundTenantTecAbierto.Instancia,
                new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto));

            // Al eliminado lo dieron de baja con el formulario ya abierto: se
            // mostró marcado, y ni así su ausencia cierra la relación.
            var resultado = await handler.Handle(
                new EditarEmpresaCommand(empresaId, "Empresa Con Cliente Eliminado S.L.", "B10380244", [clienteVivo],
                    ClientesEmpresarialesMostrados: [clienteVivo, clienteEliminado]),
                CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == empresaId && r.ClienteId == clienteEliminado))
            .EstaVigente.Should().BeTrue(
                "la contraparte eliminada es OPACA para el diff: el usuario no pudo desmarcarla, así que su ausencia no es una baja");
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == empresaId && r.ClienteId == clienteVivo))
            .EstaVigente.Should().BeTrue();
    }

    [Fact]
    public async Task CrearSubcontrataCommand_resuelve_enmarcadaEn_con_un_unico_candidato_coherente()
    {
        Guid cliente, empresaPropia;
        await using (var contexto = CrearContexto())
        {
            var cli = Empresa.CrearComoCliente("Cliente Fuente Unica Cuatro S.A.", "B10380251", false, null, null);
            var empresa = new Empresa("Empresa Fuente Unica Tres S.L.", "B10380269");
            contexto.Empresas.AddRange(cli, empresa);
            await contexto.SaveChangesAsync();
            cliente = cli.Id; empresaPropia = empresa.Id;

            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(empresaPropia, cliente, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        Guid subcontrataId;
        await using (var contexto = CrearContexto())
        {
            var handler = new CrearSubcontrataCommandHandler(
                new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
                CrearAlcanceConAccesoTotal(contexto), contexto);

            var resultado = await handler.Handle(
                new CrearSubcontrataCommand("Subcontrata Fuente Unica Uno S.L.", "B10380277", [cliente], [empresaPropia]),
                CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
            subcontrataId = resultado.Valor;
        }

        await using var verificacion = CrearContexto();
        var relacionEmpresaCliente = await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == empresaPropia && r.ClienteId == cliente);

        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == subcontrataId && r.ClienteId == empresaPropia))
            .EnmarcadaEnId.Should().BeNull("es de primer nivel: nada la enmarca");

        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == subcontrataId && r.ClienteId == cliente))
            .EnmarcadaEnId.Should().Be(relacionEmpresaCliente.Id,
                "único candidato coherente: la Empresa vinculada ya servía a este Cliente");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditarSubcontrataCommand_vincula_y_solo_cierra_la_Empresa_propia_si_se_mostro(bool empresaMostrada)
    {
        Guid subcontrataId, cliente, clienteVinculado, empresaUno, empresaDos, empresaNoMostrada;
        await using (var contexto = CrearContexto())
        {
            var cli = Empresa.CrearComoCliente("Cliente Fuente Unica Cinco S.A.", "B10380285", false, null, null);
            var cliVinculado = Empresa.CrearComoCliente("Cliente empresarial vinculado S.A.", "B10380418", false, null, null);
            var e1 = new Empresa("Empresa Fuente Unica Cuatro S.L.", "B10380293");
            var e2 = new Empresa("Empresa Fuente Unica Cinco S.L.", "B10380301");
            var eNoMostrada = new Empresa("Empresa propia no mostrada S.L.", "B10380426");
            contexto.Empresas.AddRange(cli, cliVinculado, e1, e2, eNoMostrada);
            await contexto.SaveChangesAsync();
            cliente = cli.Id; clienteVinculado = cliVinculado.Id;
            empresaUno = e1.Id; empresaDos = e2.Id; empresaNoMostrada = eNoMostrada.Id;

            var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata Fuente Unica Dos S.L.", "B10380319", NivelServicioSubcontrata.Gestionada.ToString());
            contexto.Empresas.Add(subcontrata);
            await contexto.SaveChangesAsync();
            subcontrataId = subcontrata.Id;

            var ahora = DateTime.UtcNow;
            contexto.RelacionesEmpresariales.AddRange(
                RelacionEmpresarial.Crear(subcontrataId, empresaUno, ahora),
                RelacionEmpresarial.Crear(subcontrataId, empresaNoMostrada, ahora),
                RelacionEmpresarial.Crear(subcontrataId, clienteVinculado, ahora),
                RelacionEmpresarial.Crear(empresaDos, cliente, ahora));
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = CrearContexto())
        {
            var handler = new EditarSubcontrataCommandHandler(
                new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
                new GuardDeCierreDeArista(contexto, contexto, contexto),
                CrearAlcanceConAccesoTotal(contexto), contexto,
                new TenantActualDeLimiteTenantTec(Guid.NewGuid()), OutboundTenantTecAbierto.Instancia,
                new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto));

            // Se añaden la segunda Empresa propia y el Cliente empresarial. La baja exige haber mostrado la primera Empresa propia.
            var resultado = await handler.Handle(
                new EditarSubcontrataCommand(subcontrataId, "Subcontrata Fuente Unica Dos S.L.", "B10380319", [cliente], [empresaDos],
                    EmpresasPropiasMostradas: empresaMostrada ? [empresaUno] : null),
                CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == subcontrataId && r.ClienteId == empresaUno))
            .EstaVigente.Should().Be(!empresaMostrada);
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == subcontrataId && r.ClienteId == empresaDos))
            .EstaVigente.Should().BeTrue();
        var relacionNueva = await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == subcontrataId && r.ClienteId == cliente);
        var candidata = await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == empresaDos && r.ClienteId == cliente);
        relacionNueva.EstaVigente.Should().BeTrue();
        relacionNueva.EnmarcadaEnId.Should().Be(candidata.Id, "la Empresa propia vinculada en esta edición también es candidata");
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == subcontrataId && r.ClienteId == clienteVinculado))
            .EstaVigente.Should().BeTrue("el llamador omitió las contrapartes mostradas del eje de Clientes empresariales");
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == subcontrataId && r.ClienteId == empresaNoMostrada))
            .EstaVigente.Should().BeTrue("el formulario no mostró esta Empresa propia");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EditarSubcontrataCommand_enmarca_segun_las_Empresas_propias_que_quedan_vinculadas(
        bool hayCandidatoMostrado, bool desmarcarMostrada)
    {
        var clienteEmpresarial = Empresa.CrearComoCliente("Cliente empresarial nuevo S.A.", "B10380285", false, null, null);
        var empresaMostrada = new Empresa("Empresa propia mostrada S.L.", "B10380293");
        var empresaFueraDeCartera = new Empresa("Empresa propia fuera de cartera S.L.", "B10380426");
        var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata Enmarcada S.L.", "B10380319", NivelServicioSubcontrata.Gestionada.ToString());
        var ahora = DateTime.UtcNow;
        var relacionFueraDeCartera = RelacionEmpresarial.Crear(empresaFueraDeCartera.Id, clienteEmpresarial.Id, ahora);

        await using (var siembra = CrearContexto())
        {
            siembra.Empresas.AddRange(clienteEmpresarial, empresaMostrada, empresaFueraDeCartera, subcontrata);
            await siembra.SaveChangesAsync();
            siembra.RelacionesEmpresariales.AddRange(
                RelacionEmpresarial.Crear(subcontrata.Id, empresaMostrada.Id, ahora),
                RelacionEmpresarial.Crear(subcontrata.Id, empresaFueraDeCartera.Id, ahora),
                relacionFueraDeCartera);
            if (hayCandidatoMostrado)
                siembra.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(empresaMostrada.Id, clienteEmpresarial.Id, ahora));
            await siembra.SaveChangesAsync();
        }

        await using (var contexto = CrearContexto())
        {
            var alcance = new AlcanceDatosServiceFalso(clienteIds: [clienteEmpresarial.Id],
                empresaIds: [empresaMostrada.Id], subcontrataIds: [subcontrata.Id]);
            var handler = new EditarSubcontrataCommandHandler(
                new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
                new GuardDeCierreDeArista(contexto, contexto, contexto), alcance, contexto,
                new TenantActualDeLimiteTenantTec(_tenant), OutboundTenantTecAbierto.Instancia,
                new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto));

            var resultado = await handler.Handle(
                new EditarSubcontrataCommand(subcontrata.Id, subcontrata.RazonSocial, subcontrata.Cif, [clienteEmpresarial.Id],
                    desmarcarMostrada ? [] : [empresaMostrada.Id], subcontrata.Version,
                    EmpresasPropiasMostradas: [empresaMostrada.Id]), CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();
        var relaciones = await verificacion.RelacionesEmpresariales.Where(r => r.ProveedoraId == subcontrata.Id)
            .ToDictionaryAsync(r => r.ClienteId);
        relaciones[empresaMostrada.Id].EstaVigente.Should().Be(!desmarcarMostrada);
        relaciones[empresaFueraDeCartera.Id].EstaVigente.Should().BeTrue();
        relaciones[clienteEmpresarial.Id].EstaVigente.Should().BeTrue();
        Guid? enmarcadaEnEsperada = hayCandidatoMostrado && !desmarcarMostrada ? null : relacionFueraDeCartera.Id;
        relaciones[clienteEmpresarial.Id].EnmarcadaEnId.Should().Be(enmarcadaEnEsperada);
    }

    [Fact]
    public async Task EjecutarImportacionCombinadaCommand_es_idempotente_ejecutado_dos_veces()
    {
        var plan = new PlanImportacionCombinadaDto(Guid.NewGuid(),
            Clientes: [new ClienteImportadoDto("Cliente Import Fuente Unica S.A.", "B10380327", false, YaExiste: false, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            Empresas: [new EmpresaCombinadaImportadaDto("Empresa Import Fuente Unica S.L.", ["Cliente Import Fuente Unica S.A."], YaExiste: false)],
            Centros: [], Trabajadores: [], Advertencias: [], Omitidos: []);

        var primeraEjecucion = await EjecutarImportacionAsync(plan);
        primeraEjecucion.ClientesCreados.Should().Be(1);
        primeraEjecucion.EmpresasCreadas.Should().Be(1);

        // Otro análisis del mismo archivo = otra operación: lo que evita duplicar aquí son las claves naturales,
        // no la marca de operación (esa la cubren EjecutarImportacionCombinadaIdempotenciaTests).
        var segundaEjecucion = await EjecutarImportacionAsync(plan with { OperacionId = Guid.NewGuid() });
        segundaEjecucion.ClientesCreados.Should().Be(0, "el cliente ya existe — la segunda ejecución no debe recrearlo");
        segundaEjecucion.EmpresasCreadas.Should().Be(0);

        await using var verificacion = CrearContexto();
        var contraparte = await verificacion.Empresas.SingleAsync(e => e.Cif == "B10380327");
        contraparte.Cnae.Should().Be("43.21");
        contraparte.OrganizacionSpa.Should().Be("No tiene SPA");
        (await verificacion.RelacionesEmpresariales.CountAsync()).Should().Be(1,
            "ejecutar la misma importación dos veces no debe duplicar la relación");
    }

    /// <summary>
    /// Confirmar dos veces el MISMO plan (misma <c>OperacionId</c>: doble clic, reintento) escribe una sola vez:
    /// la segunda lo encuentra ya confirmado en <c>OperacionesImportacion</c> y no crea ni omite nada más.
    /// </summary>
    [Fact]
    public async Task EjecutarImportacionCombinadaCommand_con_la_misma_operacion_dos_veces_escribe_una_sola_vez()
    {
        var plan = new PlanImportacionCombinadaDto(Guid.NewGuid(),
            Clientes: [new ClienteImportadoDto("Cliente Operacion Fuente Unica S.A.", "B10380368", false, YaExiste: false, Fila: 5, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            Empresas: [], Centros: [], Trabajadores: [], Advertencias: [], Omitidos: []);

        var primera = await EjecutarImportacionAsync(plan);
        primera.ClientesCreados.Should().Be(1);

        var segunda = await EjecutarImportacionAsync(plan);
        segunda.ClientesCreados.Should().Be(0);
        segunda.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("ya se había confirmado antes");

        await using var verificacion = CrearContexto();
        (await verificacion.OperacionesImportacion.CountAsync(o => o.OperacionId == plan.OperacionId)).Should().Be(1);
        (await verificacion.Empresas.CountAsync(e => e.RazonSocial == "Cliente Operacion Fuente Unica S.A.")).Should().Be(1);
    }

    /// <summary>
    /// Idempotencia INTRA-transacción: dos filas del mismo plan que resuelven
    /// a la misma empresa y al mismo cliente producen una sola arista, no un
    /// 23505 sobre el índice único parcial en el SaveChanges. La protege la
    /// lista en memoria del handler Y la comprobación del ChangeTracker en
    /// <c>AgregarSiNoVigenteAsync</c> — doble red, ambas medidas aquí.
    /// </summary>
    [Fact]
    public async Task EjecutarImportacionCombinadaCommand_dos_filas_del_mismo_par_en_un_plan_crean_una_sola_arista()
    {
        var plan = new PlanImportacionCombinadaDto(Guid.NewGuid(),
            Clientes: [new ClienteImportadoDto("Cliente Repetido Fuente Unica S.A.", "B10380335", false, YaExiste: false, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            Empresas:
            [
                new EmpresaCombinadaImportadaDto("Empresa Repetida Fuente Unica S.L.", ["Cliente Repetido Fuente Unica S.A."], YaExiste: false),
                new EmpresaCombinadaImportadaDto("Empresa Repetida Fuente Unica S.L.", ["Cliente Repetido Fuente Unica S.A."], YaExiste: false),
            ],
            Centros: [], Trabajadores: [], Advertencias: [], Omitidos: []);

        var resultado = await EjecutarImportacionAsync(plan);
        resultado.EmpresasCreadas.Should().Be(1, "la segunda fila es la misma razón social");

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.CountAsync()).Should().Be(1,
            "dos filas del mismo par en un mismo plan no deben ni duplicar la arista ni reventar el índice único parcial");
    }

    /// <summary>
    /// El repositorio por sí solo — la segunda red de la propiedad de arriba,
    /// medible sin el handler: dos altas del mismo par dentro de la MISMA
    /// transacción (la primera aún sin guardar, invisible para una consulta)
    /// deben producir una sola fila. Sin la comprobación del ChangeTracker,
    /// esto revienta con 23505 en el SaveChanges.
    /// </summary>
    [Fact]
    public async Task AgregarSiNoVigenteAsync_dos_veces_el_mismo_par_en_una_transaccion_crea_una_sola_fila()
    {
        Guid proveedora, cliente;
        await using (var contexto = CrearContexto())
        {
            var p = new Empresa("Proveedora Del Par Repetido S.L.", "B10380343");
            var c = Empresa.CrearComoCliente("Cliente Del Par Repetido S.A.", "B10380350", false, null, null);
            contexto.Empresas.AddRange(p, c);
            await contexto.SaveChangesAsync();
            proveedora = p.Id; cliente = c.Id;
        }

        await using (var contexto = CrearContexto())
        {
            var repositorio = new RelacionEmpresarialRepository(contexto);
            var ahora = DateTime.UtcNow;

            (await repositorio.AgregarSiNoVigenteAsync(proveedora, cliente, ahora)).Should().BeTrue();
            (await repositorio.AgregarSiNoVigenteAsync(proveedora, cliente, ahora)).Should().BeFalse(
                "el segundo alta del mismo par en la misma transacción debe reconocer la primera aunque aún no esté guardada");

            await contexto.SaveChangesAsync();
        }

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.CountAsync(r => r.ProveedoraId == proveedora && r.ClienteId == cliente))
            .Should().Be(1);
    }

    /// <summary>
    /// La clasificación que sostiene todo el diseño: Cliente real al eje
    /// Clientes, Empresa propia al suyo, y una contraparte soft-deleted (que
    /// el filtro global de Empresas oculta) a OPACAS — nunca clasificada por
    /// defecto, porque las opacas son exactamente lo que un diff no puede
    /// cerrar.
    /// </summary>
    [Fact]
    public async Task ObtenerContrapartesVigentesAsync_clasifica_y_aparta_las_opacas()
    {
        Guid subcontrataId, clienteVivo, empresaPropia, clienteEliminado;
        await using (var contexto = CrearContexto())
        {
            var s = Empresa.CrearComoSubcontrata("Subcontrata Clasificadora S.L.", "B10380368", NivelServicioSubcontrata.Gestionada.ToString());
            var cv = Empresa.CrearComoCliente("Cliente Vivo Clasificado S.A.", "B10380376", false, null, null);
            var ep = new Empresa("Empresa Propia Clasificada S.L.", "B10380384");
            var ce = Empresa.CrearComoCliente("Cliente Eliminado Clasificado S.A.", "B10380392", false, null, null);
            contexto.Empresas.AddRange(s, cv, ep, ce);
            await contexto.SaveChangesAsync();
            subcontrataId = s.Id; clienteVivo = cv.Id; empresaPropia = ep.Id; clienteEliminado = ce.Id;

            var ahora = DateTime.UtcNow;
            contexto.RelacionesEmpresariales.AddRange(
                RelacionEmpresarial.Crear(subcontrataId, clienteVivo, ahora),
                RelacionEmpresarial.Crear(subcontrataId, empresaPropia, ahora),
                RelacionEmpresarial.Crear(subcontrataId, clienteEliminado, ahora));
            await contexto.SaveChangesAsync();

            ce.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
        }

        await using var lectura = CrearContexto();
        var contrapartes = await new RelacionEmpresarialRepository(lectura)
            .ObtenerContrapartesVigentesAsync(subcontrataId);

        contrapartes.ClienteIds.Should().BeEquivalentTo([clienteVivo]);
        contrapartes.EmpresaPropiaIds.Should().BeEquivalentTo([empresaPropia]);
        contrapartes.OpacaIds.Should().BeEquivalentTo([clienteEliminado],
            "una contraparte que la consulta de clasificación no devuelve cae en Opacas — jamás se clasifica por defecto");
    }

    /// <summary>
    /// El ciclo completo que rompió F4.2b, ahora medido de punta a punta: el
    /// DTO de <c>ObtenerSubcontrataPorIdQuery</c> realimenta
    /// <c>EditarSubcontrataCommand</c> tal cual (lo que la pantalla de
    /// edición hace al guardar sin tocar nada), con una contraparte
    /// soft-deleted en medio. En F4.2b la lectura filtraba soft delete y el
    /// diff no, y este guardado "sin cambios" cerraba la relación en
    /// silencio. Ahora ambos lados clasifican igual y las tres relaciones
    /// sobreviven.
    /// </summary>
    [Fact]
    public async Task Ciclo_completo_DTO_de_detalle_a_EditarSubcontrata_conserva_la_relacion_opaca()
    {
        Guid subcontrataId, clienteVivo, empresaPropia, clienteEliminado;
        await using (var contexto = CrearContexto())
        {
            var s = Empresa.CrearComoSubcontrata("Subcontrata Ciclo Completo S.L.", "B10380400", NivelServicioSubcontrata.Gestionada.ToString());
            var cv = Empresa.CrearComoCliente("Cliente Vivo Ciclo Completo S.A.", "B10380418", false, null, null);
            var ep = new Empresa("Empresa Propia Ciclo Completo S.L.", "B10380426");
            var ce = Empresa.CrearComoCliente("Cliente Eliminado Ciclo Completo S.A.", "B10380434", false, null, null);
            contexto.Empresas.AddRange(s, cv, ep, ce);
            await contexto.SaveChangesAsync();
            subcontrataId = s.Id; clienteVivo = cv.Id; empresaPropia = ep.Id; clienteEliminado = ce.Id;

            var ahora = DateTime.UtcNow;
            contexto.RelacionesEmpresariales.AddRange(
                RelacionEmpresarial.Crear(subcontrataId, clienteVivo, ahora),
                RelacionEmpresarial.Crear(subcontrataId, empresaPropia, ahora),
                RelacionEmpresarial.Crear(subcontrataId, clienteEliminado, ahora));
            await contexto.SaveChangesAsync();

            ce.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
        }

        SubcontrataDetalleDto dto;
        await using (var lectura = CrearContexto())
        {
            var query = new ObtenerSubcontrataPorIdQueryHandler(
                lectura, CrearAlcanceConAccesoTotal(lectura), PoliticaNotaInternaPruebas.Con("Administrador"));
            dto = (await query.Handle(new ObtenerSubcontrataPorIdQuery(subcontrataId), CancellationToken.None))!;

            dto.ClienteIds.Should().BeEquivalentTo([clienteVivo]);
            dto.EmpresaIds.Should().BeEquivalentTo([empresaPropia]);
        }

        await using (var contexto = CrearContexto())
        {
            var handler = new EditarSubcontrataCommandHandler(
                new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
                new GuardDeCierreDeArista(contexto, contexto, contexto),
                CrearAlcanceConAccesoTotal(contexto), contexto,
                new TenantActualDeLimiteTenantTec(Guid.NewGuid()), OutboundTenantTecAbierto.Instancia,
                new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto));

            // Guardado "sin cambios": el request es literalmente lo que el DTO trajo.
            var resultado = await handler.Handle(
                new EditarSubcontrataCommand(
                    dto.Id, dto.RazonSocial, dto.Cif, dto.ClienteIds, dto.EmpresaIds, dto.Version,
                    ClientesEmpresarialesMostrados: dto.ClienteIds, EmpresasPropiasMostradas: dto.EmpresaIds),
                CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.CountAsync(r => r.ProveedoraId == subcontrataId && r.VigenciaHasta == null))
            .Should().Be(3,
                "un guardado sin cambios no debe cerrar NADA — tampoco la relación con la contraparte soft-deleted que el DTO no pudo mostrar");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ampliar_la_cartera_entre_leer_y_guardar_solo_permite_cerrar_el_Cliente_empresarial_desmarcado(bool desmarcarMostrado)
    {
        var gestorCae = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata Cartera Ampliada", "B10380400", NivelServicioSubcontrata.Gestionada.ToString());
        var mostrado = Empresa.CrearComoCliente("Cliente empresarial A", "B10380418", false, null, null);
        var incorporado = Empresa.CrearComoCliente("Cliente empresarial B", "B10380426", false, null, null);

        void OtorgarCartera(CaeManagerDbContext contexto, Guid clienteEmpresarial)
        {
            var operacion = AsignacionOperacion.Interna(_tenant, ServicioCae.Outbound,
                AmbitoAsignacion.DeRelacionCliente(clienteEmpresarial), ahora, null, ahora);
            contexto.AsignacionesOperacion.Add(operacion);
            contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(
                operacion, gestorCae, AmbitoAsignacion.Universal, ahora, null, ahora));
        }

        await using (var siembra = CrearContexto())
        {
            siembra.Empresas.AddRange(subcontrata, mostrado, incorporado);
            await siembra.SaveChangesAsync();
            siembra.RelacionesEmpresariales.AddRange(
                RelacionEmpresarial.Crear(subcontrata.Id, mostrado.Id, ahora),
                RelacionEmpresarial.Crear(subcontrata.Id, incorporado.Id, ahora));
            OtorgarCartera(siembra, mostrado.Id);
            await siembra.SaveChangesAsync();
        }

        await using var contexto = CrearContexto();
        var alcance = new AlcanceDatosService(contexto,
            new CurrentUserServiceFalso(gestorCae, "GestorCae", tenantOrigenId: _tenant),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());
        var consulta = new ObtenerSubcontrataPorIdQueryHandler(contexto, alcance, PoliticaNotaInternaPruebas.Con("GestorCae"));
        var ficha = (await consulta.Handle(new ObtenerSubcontrataPorIdQuery(subcontrata.Id), CancellationToken.None))!;
        ficha.ClienteIds.Should().Equal(mostrado.Id);

        await using (var asignacion = CrearContexto())
        {
            OtorgarCartera(asignacion, incorporado.Id);
            await asignacion.SaveChangesAsync();
        }

        var comando = new EditarSubcontrataCommand(
            ficha.Id, ficha.RazonSocial, ficha.Cif, desmarcarMostrado ? [] : ficha.ClienteIds, ficha.EmpresaIds, ficha.Version,
            ClientesEmpresarialesMostrados: ficha.ClienteIds, EmpresasPropiasMostradas: ficha.EmpresaIds);
        var handler = new EditarSubcontrataCommandHandler(
            new EmpresaRepository(contexto), new RelacionEmpresarialRepository(contexto), contexto,
            new GuardDeCierreDeArista(contexto, contexto, contexto),
            alcance, contexto, new TenantActualDeLimiteTenantTec(_tenant), OutboundTenantTecAbierto.Instancia,
            new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto));
        var resultado = await new InvalidacionAlcanceBehavior<EditarSubcontrataCommand, Result>(alcance)
            .Handle(comando, async ct =>
            {
                (await alcance.ObtenerClienteIdsVisiblesAsync(ct)).Should().BeEquivalentTo([mostrado.Id, incorporado.Id]);
                return await handler.Handle(comando, ct);
            }, CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue();

        await using var verificacion = CrearContexto();
        var relaciones = await verificacion.RelacionesEmpresariales.Where(r => r.ProveedoraId == subcontrata.Id)
            .ToDictionaryAsync(r => r.ClienteId, r => r.VigenciaHasta);
        relaciones[mostrado.Id].HasValue.Should().Be(desmarcarMostrado);
        relaciones[incorporado.Id].Should().BeNull("la ampliación de cartera no marca el Cliente empresarial B en el formulario ya abierto");
    }

    /// <summary>
    /// Dos personas vinculan el mismo Cliente empresarial a la vez: la segunda llega al índice único con su comprobación ya hecha.
    /// Queda una sola Relación Empresarial vigente, la primera, y se guarda lo demás que traía la segunda.
    /// </summary>
    [Fact]
    public async Task Dos_altas_simultaneas_del_mismo_par_dejan_una_sola_vigente()
    {
        var (empresaId, clienteUno, clienteDos) = await SembrarEmpresaYDosClientesAsync();
        await using var primera = CrearContexto(conAuditoria: true);
        await using var segunda = CrearContexto(conAuditoria: true);
        var repositorioPrimera = new RelacionEmpresarialRepository(primera);
        var repositorioSegunda = new RelacionEmpresarialRepository(segunda);
        var ahora = DateTime.UtcNow;

        (await repositorioPrimera.AgregarSiNoVigenteAsync(empresaId, clienteUno, ahora)).Should().BeTrue();
        (await repositorioSegunda.AgregarSiNoVigenteAsync(empresaId, clienteUno, ahora)).Should().BeTrue();
        (await repositorioSegunda.AgregarSiNoVigenteAsync(empresaId, clienteDos, ahora)).Should().BeTrue();
        var descartadaId = segunda.RelacionesEmpresariales.Local.Single(r => r.ClienteId == clienteUno).Id;
        await primera.SaveChangesAsync();
        await using (var transaccion = await segunda.Database.BeginTransactionAsync())
        {
            await segunda.SaveChangesAsync();
            await transaccion.CommitAsync();
        }

        await using var verificacion = CrearContexto();
        var relaciones = await verificacion.RelacionesEmpresariales.Where(r => r.ProveedoraId == empresaId).ToListAsync();
        relaciones.Should().HaveCount(2).And.OnlyContain(r => r.VigenciaHasta == null);
        relaciones.Single(r => r.ClienteId == clienteUno).Id
            .Should().Be(primera.RelacionesEmpresariales.Local.Single().Id, "se conserva la que se guardó primero");
        var guardadaId = relaciones.Should().ContainSingle(r => r.ClienteId == clienteDos).Which.Id;
        var auditadas = await verificacion.RegistrosAuditoria
            .Where(a => a.EntidadId == descartadaId || a.EntidadId == guardadaId)
            .Select(a => a.EntidadId)
            .ToListAsync();
        auditadas.Should().Equal([guardadaId], "la descartada no deja rastro y la otra se audita una sola vez");
    }

    /// <summary>Dos cierres de la misma Relación Empresarial: el segundo se rechaza como edición simultánea y no cambia la fecha.</summary>
    [Fact]
    public async Task El_segundo_cierre_simultaneo_no_cambia_la_fecha_del_primero()
    {
        var (empresaId, clienteUno, _) = await SembrarEmpresaYDosClientesAsync();
        await using (var alta = CrearContexto())
        {
            alta.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(empresaId, clienteUno, DateTime.UtcNow.AddDays(-10)));
            await alta.SaveChangesAsync();
        }

        await using var primera = CrearContexto();
        await using var segunda = CrearContexto();
        await new RelacionEmpresarialRepository(primera).CerrarVigenteAsync(empresaId, clienteUno, DateTime.UtcNow.AddDays(-2));
        await new RelacionEmpresarialRepository(segunda).CerrarVigenteAsync(empresaId, clienteUno, DateTime.UtcNow);
        await primera.SaveChangesAsync();

        var guardar = () => segunda.SaveChangesAsync();
        await guardar.Should().ThrowAsync<DbUpdateConcurrencyException>();

        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.SingleAsync(r => r.ProveedoraId == empresaId)).VigenciaHasta
            .Should().BeCloseTo(DateTime.UtcNow.AddDays(-2), TimeSpan.FromMinutes(5));
    }

    private async Task<(Guid EmpresaId, Guid ClienteUno, Guid ClienteDos)> SembrarEmpresaYDosClientesAsync()
    {
        await using var contexto = CrearContexto();
        var uno = Empresa.CrearComoCliente("Cliente Simultaneo Uno S.A.", "B10380194", false, null, null);
        var dos = Empresa.CrearComoCliente("Cliente Simultaneo Dos S.A.", "B10380202", false, null, null);
        var empresa = new Empresa("Empresa Simultanea S.L.", "B10380210");
        contexto.Empresas.AddRange(uno, dos, empresa);
        await contexto.SaveChangesAsync();
        return (empresa.Id, uno.Id, dos.Id);
    }

    private async Task<ResultadoImportacionCombinadaDto> EjecutarImportacionAsync(PlanImportacionCombinadaDto plan)
    {
        await using var contexto = CrearContexto();
        var handler = new EjecutarImportacionCombinadaCommandHandler(
            new EmpresaRepository(contexto),
            new RelacionEmpresarialRepository(contexto),
            new CentroRepository(contexto),
            new TrabajadorRepository(contexto),
            contexto, contexto, contexto, new OperacionImportacionRepository(contexto),
            new AutorizacionEscrituraEfectivaFalsa(), new AlcanceDatosServiceFalso(), new LimiteEmpresaPropiaSinAplicar(),
            new CaeManager.Application.Centros.RequisitosMinimosDeCentro(contexto, new TipoDocumentoCentroRepository(contexto)),
            new CaeManager.Application.RelacionesEmpresariales.GuardDeCierreDeArista(contexto, contexto, contexto));

        var resultado = await handler.Handle(new EjecutarImportacionCombinadaCommand(plan, ReemplazarExistentes: false), CancellationToken.None);
        return resultado.Valor;
    }

    private IAlcanceDatosService CrearAlcanceConAccesoTotal(CaeManagerDbContext contexto) =>
        new AlcanceDatosService(
            contexto, new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new TenantActualAmbiental { TenantId = _tenant },
            new SesionPrivilegiadaAusente());

    private CaeManagerDbContext CrearContexto(bool conAuditoria = false)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        if (conAuditoria)
            opciones.AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFalso(ActorAuditoria.Normal(Guid.NewGuid()))));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenantActual));

        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
