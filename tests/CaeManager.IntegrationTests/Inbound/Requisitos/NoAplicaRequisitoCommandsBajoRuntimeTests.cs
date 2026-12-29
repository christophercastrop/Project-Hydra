using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EditarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarPlantillaRequisitos;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

/// <summary>
/// B-16 bajo <c>cae_app_runtime</c> con contexto firmado: los Commands de «No aplica» escriben en <c>ExcepcionesRequisito</c>
/// con los permisos de columna de la migración <c>AnadeEsquemaRequisitosOla1</c>. Marcar crea la fila con inicio hoy, Editar
/// cambia solo columnas concedidas, retirar es editar con fin hoy, otro Tenant TCE no ve ni edita la fila, y la base rechaza un
/// «No aplica» N1 aunque se salte el dominio. La exclusión por periodo <c>EX_ExcepcionesRequisito_UnNoAplicaVigente</c>
/// (migración <c>ExcluyeDosNoAplicaVigentes</c>) rechaza el segundo de dos Marcar simultáneos, que responde el duplicado.
/// La lectura de B-11 (<c>ObtenerRequisitosNoAplicaContratoQuery</c>) trae bajo el runtime la Version guardada, y otro Tenant
/// TCE recibe nulo.
/// </summary>
public partial class NoAplicaRequisitoCommandsBajoRuntimeTests : IAsyncLifetime
{
    // Un solo reloj para la siembra y los handlers: una ejecución que cruce la medianoche de Madrid no cambia de «hoy».
    private static readonly TimeProvider Reloj = new RelojFijo(DateTimeOffset.UtcNow);
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy(Reloj);

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tceY = new("Tenant TCE Y");
    private readonly Tenant _tec = new("Tenant TEC");
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private Guid _trabajador;
    private Guid _sinAsignar;
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();
    private Guid _contrato;
    private Guid _otroContrato;
    private Guid _requisitoN2;
    private Guid _requisitoN1;
    private Guid _tipoDocumento;
    private Guid _respaldo;

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tceX.Id);
        contexto.Tenants.AddRange(_tceX, _tceY, _tec);
        var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
        Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.GestorCae]);
        Cuenta(contexto, _usuarioY, _tceY.Id, roles[Roles.GestorCae]);
        Cuenta(contexto, _usuarioTec, _tec.Id, roles[Roles.Administrador]);
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var contratista = new Empresa("Empresa contratista", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo");
        var otroCentro = new Centro(cliente.Id, cliente.Id, "Otro centro de trabajo");
        contexto.Centros.AddRange(centro, otroCentro);
        var tipo = new TipoDocumento("Formación del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
        _tipoDocumento = tipo.Id;
        var legal = new TipoDocumento("Formación en prevención", null, false, 1, AmbitoAplicacion.Trabajador);
        var tipoRespaldo = new TipoDocumento("Respaldo de excepción", null, false, 2, AmbitoAplicacion.Empresa);
        contexto.TiposDocumento.AddRange(tipo, legal, tipoRespaldo);
        var baseN1 = new RequisitoBase("b16-n1", "Base N1", "Norma", NivelExigencia.N1);
        var baseN2 = new RequisitoBase("b16-n2", "Base N2", "Convenio", NivelExigencia.N2);
        contexto.CatalogoRequisitosBase.AddRange(baseN1, baseN2);
        await contexto.SaveChangesAsync();

        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        var n2 = plantilla.AnadirRequisito(tipo, baseN2, Basicos with { Origen = OrigenRequisito.Convenio });
        var n1 = plantilla.AnadirRequisito(legal, baseN1, Basicos with { Origen = OrigenRequisito.LegalN1 });
        contexto.PlantillasRequisitos.Add(plantilla);
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, Hoy.AddDays(-10), null, null);
        var otroContrato = ContratoAcceso.Crear(cliente.Id, otroCentro.Id, contratista.Id, Hoy.AddDays(-5), null, null);
        contrato.VincularTenantContratista(_tec.Id);
        otroContrato.VincularTenantContratista(_tec.Id);
        contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound,
            "cus_NoAplica", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
        contexto.ContratosAcceso.AddRange(contrato, otroContrato);
        var respaldo = Documento.DeEmpresa(cliente.Id, tipoRespaldo.Id, Hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
        contexto.Documentos.Add(respaldo);
        await contexto.SaveChangesAsync();
        (_contrato, _otroContrato, _requisitoN2, _requisitoN1, _respaldo) = (contrato.Id, otroContrato.Id, n2.Id, n1.Id, respaldo.Id);

        await using (var tec = Contexto(_tec.Id))
        {
            var propia = new Empresa("Empresa contratista", "B10380194");
            tec.Empresas.Add(propia);
            await tec.SaveChangesAsync();
            var ana = Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z");
            var luis = Trabajador.DeEmpresa(propia.Id, "Luis", "Ruiz", "00000000T");
            tec.Trabajadores.AddRange(ana, luis);
            await tec.SaveChangesAsync();
            (_trabajador, _sinAsignar) = (ana.Id, luis.Id);
        }

        await using var runtime = Contexto(_tec.Id, _usuarioTec);
        runtime.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_usuarioTec, "v1", DateTime.UtcNow));
        runtime.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_tceX.Id, _usuarioTec, DateTime.UtcNow));
        runtime.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            _tceX.Id, _contrato, centro.Id, _trabajador, _usuarioTec, DateTime.UtcNow));
        await runtime.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task La_retirada_espera_a_la_Actividad_en_curso_y_relee_el_contrato_antes_de_quitar_el_N1()
    {
        var actividad = new ActividadCatalogo("actividad-legal", "Actividad de prueba");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        await using (var siembra = Contexto(_tceX.Id))
        {
            siembra.CatalogoActividades.Add(actividad);
            var norma = await siembra.CatalogoRequisitosBase.SingleAsync(r => r.Codigo == "b16-n1");
            var tipo = await siembra.TiposDocumento.SingleAsync(t => t.Id == _tipoDocumento);
            plantilla.AnadirRequisito(tipo, norma, Basicos with { Origen = OrigenRequisito.Actividad });
            siembra.PlantillasRequisitos.Add(plantilla);
            await siembra.SaveChangesAsync();
        }

        await using var escritor = Contexto(_tceX.Id, _usuarioX);
        await using var alta = await escritor.Database.BeginTransactionAsync();
        var contrato = await new ContratoAccesoRepository(escritor).ObtenerBloqueandoCierreAsync(_contrato);
        escritor.ActividadesContrato.Add(ActividadContrato.Anadir(contrato!, actividad, _usuarioX, Hoy, Hoy));
        await escritor.SaveChangesAsync();

        await using var retirada = Contexto(_tceX.Id, _usuarioX);
        await using var intento = await retirada.Database.BeginTransactionAsync();
        var conexion = (NpgsqlConnection)retirada.Database.GetDbConnection();
        var repositorio = new PlantillaRequisitosRepository(retirada);
        var leida = await repositorio.ObtenerPorIdAsync(plantilla.Id);
        var pendiente = leida!.IntentarRetirarAsync(repositorio, Hoy, default);
        await EsperarAQueEspereAOtraTransaccionAsync((NpgsqlConnection)escritor.Database.GetDbConnection(), conexion.ProcessID, pendiente);
        await alta.CommitAsync();
        (await pendiente.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeFalse();
        leida.Activa.Should().BeTrue();
    }

    [Fact]
    public async Task El_contrato_abierto_conserva_la_plantilla_del_N1_bajo_runtime()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var id = await contexto.RequisitosPlantilla.Where(r => r.Id == _requisitoN1).Select(r => r.PlantillaId).SingleAsync();
        var version = await contexto.PlantillasRequisitos.Where(p => p.Id == id).Select(p => p.Version).SingleAsync();
        var handler = new RetirarPlantillaRequisitosCommandHandler(new PlantillaRequisitosRepository(contexto),
            new AlcanceDatosServiceFalso(), contexto, new AutorizacionQuePermite(), new TransaccionDeComando(contexto), Reloj);

        var resultado = await handler.Handle(new RetirarPlantillaRequisitosCommand(id, version), default);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        (await lectura.PlantillasRequisitos.AnyAsync(p => p.Id == id && p.Activa && p.Version == version)).Should().BeTrue();
        (await lectura.RequisitosPlantilla.AnyAsync(r => r.Id == _requisitoN1 && r.Activo && r.BloqueaAcceso)).Should().BeTrue();
    }

    [Fact]
    public async Task Marcar_editar_y_retirar_bajo_el_runtime_escriben_la_fila_y_otro_Tenant_no_la_ve()
    {
        var trabajador = _trabajador;
        Guid excepcionId;
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
            var marcado = await Marcar(contexto).Handle(
                new MarcarNoAplicaRequisitoCommand(_contrato, _requisitoN2, trabajador, "No usará la máquina", "Ana Ruiz",
                    "Directora de PRL", _respaldo),
                CancellationToken.None);
            marcado.EsExitoso.Should().BeTrue(marcado.Error.Mensaje);
            excepcionId = marcado.Valor;
        }

        // La retirada posterior no impide editar, acortar ni retirar la excepción ya registrada.
        await using (var tec = Contexto(_tec.Id, _usuarioTec))
        {
            (await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync()).Retirar(_usuarioTec, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }

        ExcepcionRequisito guardada;
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            guardada = await contexto.ExcepcionesRequisito.AsNoTracking().SingleAsync(e => e.Id == excepcionId);
            guardada.VigenteDesde.Should().Be(Hoy);
            guardada.VigenteHasta.Should().BeNull();
            guardada.SujetoId.Should().Be(trabajador);
            guardada.NivelOrigenRequisito.Should().Be(NivelExigencia.N2);

            var editado = await Editar(contexto).Handle(
                new EditarNoAplicaRequisitoCommand(excepcionId, guardada.Version, "Solo acompaña", "Ana Ruiz", "Directora de PRL",
                    _respaldo, Hoy.AddDays(30)),
                CancellationToken.None);
            editado.EsExitoso.Should().BeTrue(editado.Error.Mensaje);
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var editada = await contexto.ExcepcionesRequisito.AsNoTracking().SingleAsync(e => e.Id == excepcionId);
            editada.Motivo.Should().Be("Solo acompaña");
            editada.VigenteHasta.Should().Be(Hoy.AddDays(30));
            editada.VigenteDesde.Should().Be(Hoy, "editar no cambia el inicio (Q11)");
            editada.Version.Should().NotBe(guardada.Version);

            var retirado = await Editar(contexto).Handle(
                new EditarNoAplicaRequisitoCommand(excepcionId, editada.Version, "Solo acompaña", "Ana Ruiz", "Directora de PRL",
                    _respaldo, Hoy),
                CancellationToken.None);
            retirado.EsExitoso.Should().BeTrue(retirado.Error.Mensaje);
        }

        Guid versionReal;
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var retirada = await contexto.ExcepcionesRequisito.AsNoTracking().SingleAsync(e => e.Id == excepcionId);
            retirada.VigenteHasta.Should().Be(Hoy, "retirar es editar con fin hoy (D-23)");
            versionReal = retirada.Version;
        }

        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
        {
            (await contexto.ExcepcionesRequisito.IgnoreQueryFilters().CountAsync()).Should().Be(0, "RLS, sin el filtro de EF");
            var ajeno = await Editar(contexto).Handle(
                new EditarNoAplicaRequisitoCommand(excepcionId, versionReal, "Intento", "Otro", "Otro", _respaldo, Hoy),
                CancellationToken.None);
            ajeno.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.NoEncontrado.Codigo, "el Tenant Y no ve el «No aplica» del X");
        }
    }

    [Fact]
    public async Task La_lectura_de_No_aplica_bajo_el_runtime_trae_la_Version_guardada_y_otro_Tenant_recibe_nulo()
    {
        Guid excepcionId;
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var marcado = await Marcar(contexto).Handle(
                new MarcarNoAplicaRequisitoCommand(_contrato, _requisitoN2, null, "No aplica en este contrato", "Ana Ruiz",
                    "Directora de PRL", _respaldo),
                CancellationToken.None);
            marcado.EsExitoso.Should().BeTrue(marcado.Error.Mensaje);
            excepcionId = marcado.Valor;
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
            var guardada = await contexto.ExcepcionesRequisito.AsNoTracking().SingleAsync(e => e.Id == excepcionId);
            var lectura = await Leer(contexto).Handle(new ObtenerRequisitosNoAplicaContratoQuery(_contrato), CancellationToken.None);

            lectura.Should().NotBeNull();
            lectura!.Requisitos.Select(r => r.RequisitoId).Should().BeEquivalentTo(new[] { _requisitoN2, _requisitoN1 });
            lectura.Requisitos.Single(r => r.RequisitoId == _requisitoN1).AdmiteNoAplica.Should().BeFalse();
            var noAplica = lectura.Requisitos.Single(r => r.RequisitoId == _requisitoN2).NoAplica.Should().ContainSingle().Subject;
            noAplica.ExcepcionId.Should().Be(excepcionId);
            noAplica.Version.Should().Be(guardada.Version);
            noAplica.VigenteDesde.Should().Be(Hoy);
            noAplica.DocumentoRespaldoId.Should().Be(_respaldo);
        }

        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
        {
            (await Leer(contexto).Handle(new ObtenerRequisitosNoAplicaContratoQuery(_contrato), CancellationToken.None))
                .Should().BeNull("el Tenant Y no ve el contrato de acceso del X");
        }
    }

    [Fact]
    public async Task Editar_tras_retirar_el_requisito_responde_como_en_otro_Tenant_y_conserva_la_fila()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var marcado = await Marcar(contexto).Handle(
            new MarcarNoAplicaRequisitoCommand(_contrato, _requisitoN2, null, "Tarea prevista", "Ana Ruiz",
                "Directora de PRL", _respaldo, Hoy.AddDays(7)), CancellationToken.None);
        marcado.EsExitoso.Should().BeTrue(marcado.Error.Mensaje);
        var lectura = await Leer(contexto).Handle(new ObtenerRequisitosNoAplicaContratoQuery(_contrato), CancellationToken.None);
        var fila = lectura!.Requisitos.Single(r => r.RequisitoId == _requisitoN2);
        var leido = fila.NoAplica.Single();
        var cambio = new EditarNoAplicaRequisitoCommand(leido.ExcepcionId, leido.Version, "Cambio de tarea",
            leido.AutorizadoPorNombre, leido.AutorizadoPorCargo, _respaldo, Hoy.AddDays(30));
        var obsoleto = cambio with { Version = Guid.NewGuid() };
        var editar = Editar(contexto);
        (await editar.Handle(obsoleto, CancellationToken.None)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);

        await using (var segundo = Contexto(_tceX.Id, _usuarioX))
        {
            var plantilla = await segundo.PlantillasRequisitos.Include(p => p.Requisitos).SingleAsync(p => p.Id == fila.PlantillaId);
            plantilla.RetirarRequisito(_requisitoN2);
            await segundo.SaveChangesAsync();
        }

        await using var otroTenant = Contexto(_tceY.Id, _usuarioY);
        var ajeno = await Editar(otroTenant).Handle(cambio, CancellationToken.None);
        ajeno.Error.Should().Be(NoAplicaRequisitoErrores.NoEncontrado);
        (await editar.Handle(cambio, CancellationToken.None)).Error.Should().Be(ajeno.Error);
        (await editar.Handle(obsoleto, CancellationToken.None)).Error.Should().Be(ajeno.Error);
        var conservada = await contexto.ExcepcionesRequisito.AsNoTracking().SingleAsync(e => e.Id == leido.ExcepcionId);
        conservada.Motivo.Should().Be(leido.Motivo);
        conservada.VigenteHasta.Should().Be(leido.VigenteHasta);
        conservada.Version.Should().Be(leido.Version);
    }

    [Fact]
    public async Task Marcar_sobre_un_requisito_N1_falla_en_el_Command_y_la_base_lo_rechaza_aunque_se_salte_el_dominio()
    {
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var resultado = await Marcar(contexto).Handle(
                new MarcarNoAplicaRequisitoCommand(_contrato, _requisitoN1, null, "Motivo", "Ana Ruiz", "Directora de PRL", _respaldo),
                CancellationToken.None);
            resultado.EsFallido.Should().BeTrue();
            (await contexto.ExcepcionesRequisito.CountAsync()).Should().Be(0);

            var fallo = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO "ExcepcionesRequisito"
                    ("Id", "TenantId", "ContratoAccesoId", "RequisitoId", "NivelOrigenRequisito", "Motivo", "AutorizadoPorNombre",
                     "AutorizadoPorCargo", "DocumentoRespaldoId", "MarcadoPorUsuarioId", "VigenteDesde", "Version", "CreadoEnUtc", "EstaEliminado")
                VALUES (gen_random_uuid(), {0}, {1}, {2}, 'N1', 'Motivo', 'Ana Ruiz', 'Cargo', {3}, {4}, {5}, gen_random_uuid(), now(), false)
                """, _tceX.Id, _contrato, _requisitoN1, _respaldo, _usuarioX, Hoy)).Should().ThrowAsync<PostgresException>();

            fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            fallo.Which.ConstraintName.Should().Be("CK_ExcepcionesRequisito_NuncaN1");
        }
    }

    [Fact]
    public async Task Dos_Marcar_simultaneos_del_mismo_requisito_y_sujeto_el_segundo_choca_con_la_exclusion_y_responde_el_duplicado()
    {
        var trabajador = _trabajador;
        var peticion = new MarcarNoAplicaRequisitoCommand(_contrato, _requisitoN2, trabajador, "No usará la máquina", "Ana Ruiz",
            "Directora de PRL", _respaldo);

        // El primero guarda dentro de una transacción que aún no confirma: el segundo no ve su fila al leer Q12, la inserta y
        // queda esperando a que el primero acabe. Al confirmar el primero, la exclusión rechaza la del segundo (23P01).
        await using var primero = Contexto(_tceX.Id, _usuarioX);
        await using var transaccion = await primero.Database.BeginTransactionAsync();
        var ganado = await Marcar(primero).Handle(peticion, CancellationToken.None);
        ganado.EsExitoso.Should().BeTrue(ganado.Error.Mensaje);

        await using var segundo = Contexto(_tceX.Id, _usuarioX);
        await segundo.Database.OpenConnectionAsync();
        var pidSegundo = await segundo.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
        var perdido = Marcar(segundo).Handle(peticion, CancellationToken.None);
        await using (var observadora = new NpgsqlConnection(_cadena))
        {
            await observadora.OpenAsync();
            await EsperarAQueEspereAOtraTransaccionAsync(observadora, pidSegundo, perdido);
        }

        await transaccion.CommitAsync();
        var resultado = await perdido.WaitAsync(TimeSpan.FromSeconds(30));

        resultado.EsFallido.Should().BeTrue("la exclusión por periodo rechaza el segundo «No aplica» vigente");
        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.Duplicado.Codigo);
        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        (await lectura.ExcepcionesRequisito.CountAsync(e => e.SujetoId == trabajador)).Should().Be(1);
    }

    [Fact]
    public async Task La_exclusion_por_periodo_deja_convivir_sujetos_distintos_y_periodos_que_no_se_tocan_y_rechaza_el_solape()
    {
        var pilar = Guid.NewGuid();
        var luis = Guid.NewGuid();
        await using var contexto = Contexto(_tceX.Id, _usuarioX);

        // Conviven: dos Trabajadores distintos, uno de todo el contrato junto a uno de un Trabajador, uno retirado ayer y otro
        // nuevo de hoy sobre el mismo sujeto, uno eliminado que se solapa con uno vigente, y el mismo de todo el contrato en
        // otro contrato de acceso.
        await InsertarAsync(contexto, pilar, Hoy, null);
        await InsertarAsync(contexto, luis, Hoy, null);
        await InsertarAsync(contexto, null, Hoy, null);
        var conRetiradoAyer = Guid.NewGuid();
        await InsertarAsync(contexto, conRetiradoAyer, Hoy.AddDays(-10), Hoy.AddDays(-1));
        await InsertarAsync(contexto, conRetiradoAyer, Hoy, null);
        await InsertarAsync(contexto, pilar, Hoy.AddDays(-10), null, eliminado: true);
        await InsertarAsync(contexto, null, Hoy, null, contrato: _otroContrato);

        // Chocan: uno retirado hoy sigue valiendo hoy (fin inclusivo), y otro de todo el contrato sobre el que ya hay.
        var conRetiradoHoy = Guid.NewGuid();
        await InsertarAsync(contexto, conRetiradoHoy, Hoy.AddDays(-10), Hoy);
        foreach (var (sujeto, que) in new[] { ((Guid?)conRetiradoHoy, "retirado hoy"), (null, "todo el contrato") })
        {
            var fallo = await FluentActions.Awaiting(() => InsertarAsync(contexto, sujeto, Hoy, null))
                .Should().ThrowAsync<PostgresException>(que);
            fallo.Which.SqlState.Should().Be(PostgresErrorCodes.ExclusionViolation, que);
            fallo.Which.ConstraintName.Should().Be("EX_ExcepcionesRequisito_UnNoAplicaVigente", que);
        }
    }

    private Task InsertarAsync(
        CaeManagerDbContext contexto, Guid? sujeto, DateOnly desde, DateOnly? hasta, bool eliminado = false, Guid? contrato = null) =>
        contexto.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "ExcepcionesRequisito"
                ("Id", "TenantId", "ContratoAccesoId", "RequisitoId", "NivelOrigenRequisito", "SujetoId", "Motivo", "AutorizadoPorNombre",
                 "AutorizadoPorCargo", "DocumentoRespaldoId", "MarcadoPorUsuarioId", "VigenteDesde", "VigenteHasta", "Version",
                 "CreadoEnUtc", "EstaEliminado")
            VALUES (gen_random_uuid(), @tenant, @contrato, @requisito, 'N2', @sujeto, 'Motivo', 'Ana Ruiz', 'Cargo', @respaldo, @usuario,
                    @desde, @hasta, gen_random_uuid(), now(), @eliminado)
            """,
            new NpgsqlParameter("tenant", _tceX.Id), new NpgsqlParameter("contrato", contrato ?? _contrato),
            new NpgsqlParameter("requisito", _requisitoN2),
            new NpgsqlParameter("sujeto", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)sujeto ?? DBNull.Value },
            new NpgsqlParameter("respaldo", _respaldo), new NpgsqlParameter("usuario", _usuarioX), new NpgsqlParameter("desde", desde),
            new NpgsqlParameter("hasta", NpgsqlTypes.NpgsqlDbType.Date) { Value = (object?)hasta ?? DBNull.Value },
            new NpgsqlParameter("eliminado", eliminado));

    private static async Task EsperarAQueEspereAOtraTransaccionAsync(NpgsqlConnection observadora, int pid, Task escritura)
    {
        // Sondeo del catálogo, no un tiempo fijo: termina en cuanto el segundo espera a que el primero confirme o deshaga.
        var limite = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            if (escritura.IsCompleted)
            {
                await escritura; // propaga el error, si lo hubo
                throw new InvalidOperationException("La escritura terminó sin esperar a la otra transacción.");
            }
            await using (var espera = new NpgsqlCommand(
                             $"SELECT count(*) FROM pg_locks WHERE locktype = 'transactionid' AND NOT granted AND pid = {pid}", observadora))
                if ((long)(await espera.ExecuteScalarAsync())! >= 1)
                    return;
            DateTime.UtcNow.Should().BeBefore(limite, "la escritura no llegó a esperar a la otra transacción");
            await Task.Delay(20);
        }
    }

    private MarcarNoAplicaRequisitoCommandHandler Marcar(CaeManagerDbContext contexto) =>
        new(new ContratoAccesoRepository(contexto), new ExcepcionRequisitoRepository(contexto), contexto, contexto, contexto,
            new AlcanceDatosServiceFalso(), new TransaccionDeComando(contexto), contexto,
            new CurrentUserServiceFalso(_usuarioX, Roles.GestorCae, tenantOrigenId: _tceX.Id), Reloj, new AutorizacionQuePermite());

    private static EditarNoAplicaRequisitoCommandHandler Editar(CaeManagerDbContext contexto) =>
        new(new ExcepcionRequisitoRepository(contexto), new ContratoAccesoRepository(contexto), contexto, new AlcanceDatosServiceFalso(),
            new TransaccionDeComando(contexto), contexto, Reloj, new AutorizacionQuePermite(),
            new Mediator(new ServiceCollection()
                .AddSingleton<IRequestHandler<ObtenerRequisitosNoAplicaContratoQuery, RequisitosNoAplicaContratoDto?>>(Leer(contexto))
                .BuildServiceProvider()));

    private static ObtenerRequisitosNoAplicaContratoQueryHandler Leer(CaeManagerDbContext contexto) =>
        new(contexto, contexto, contexto, new AlcanceDatosServiceFalso(), Reloj, new AutorizacionQuePermite(), contexto, contexto);

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra). Con usuario: cae_app_runtime con contexto firmado.
    // Con «perdida»: estrategia de reintentos y auditoría, como en la aplicación (la recuperación la usa de testigo).
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, PerdidaDeRespuestaDelCommit? perdida = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.GestorCae, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n =>
            {
                n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (perdida is not null) n.EnableRetryOnFailure(1);
            });
        if (perdida is not null && usuario is { } actor)
            opciones.AddInterceptors(perdida, new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(actor))));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    private sealed class AutorizacionQuePermite : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
