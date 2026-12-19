# Sifen API

API independiente en ASP.NET Core y .NET 10 para generar, validar, firmar, importar y transmitir documentos electrónicos paraguayos del perfil implementado. La generación de una factura y su validación local se pueden probar con Swagger, sin certificado ni conexión a SIFEN.

## Demostración local

```powershell
pwsh -NoProfile -File ./tools/Get-SifenSchemas.ps1
dotnet restore
pwsh -NoProfile -File ./examples/Start-Local.ps1
```

El primer comando descarga los XSD oficiales y valida sus sumas SHA-256. La compilación incorpora los XSD y la validación de documentos funciona offline. [Procedencia de los esquemas](TERCEROS.md)

Abra [Swagger UI](http://127.0.0.1:5180/swagger), pulse **Authorize** y pegue la clave temporal que muestra la consola. Ejecute **POST /v1/documents/generate** con el cuerpo de [factura.json](examples/factura.json). Recibirá el CDC, el XML y los resultados locales. La fecha de emisión se informa como hora civil de Paraguay, con segundos y sin zona horaria.

Para validar un documento, envíe su XML original en Base64 mediante `{"xml":"…"}`. En PowerShell se obtiene con `[Convert]::ToBase64String([IO.File]::ReadAllBytes($ruta))`. El servicio conserva los bytes originales en una importación aceptada. Las respuestas de error usan `application/problem+json`.

## Configuración

Configure PostgreSQL mediante `ConnectionStrings__Sifen`. En una base vacía dedicada a esta API, active `Sifen__CrearBase=true` en el primer arranque para crear el esquema inicial con EF Core. El servicio puede generar y validar sin base. Importación, emisión, consultas almacenadas, lotes, eventos y contadores requieren PostgreSQL.

Aprovisione clientes y contribuyentes mediante configuración. Puede usar variables de entorno, secretos de usuario en desarrollo o el proveedor de secretos del entorno. Para la primera clave y contribuyente use los siguientes nombres. Incremente los índices para agregar otros.

| Variable | Valor |
| --- | --- |
| `Sifen__Clientes__0__Id` | Identificador estable del cliente |
| `Sifen__Clientes__0__ApiKeySha256` | SHA‑256 hexadecimal de una clave aleatoria de 32 bytes codificada en hex. Entregue la clave original al cliente por canal seguro |
| `Sifen__Clientes__0__Contribuyentes__0__Ruc`, `…__Dv` | RUC y DV del contribuyente |
| `…__Ambiente` | `Pruebas` por defecto o `Produccion` |
| `…__Perfil` | `Nt010` por defecto o `PaqueteXsd` |
| `…__Pfx`, `…__PfxPassword` | Ruta al certificado P12/PFX y contraseña |
| `…__CscId`, `…__Csc` | Identificador CSC y código confidencial del ambiente |
| `Sifen__Transmitir`, `…__Transmitir` | Ambos `true` habilitan las llamadas SIFEN del contribuyente |
| `Sifen__PermitirProduccion` | Habilitación adicional para producción. Por defecto es `false` |

Cada petición de negocio requiere `X-API-Key`. Si la clave tiene más de un contribuyente, incluya `X-Contribuyente` con el RUC sin DV. Swagger se habilita en desarrollo o con `Sifen__Swagger=true`. Para accesos fuera de localhost, termine HTTPS en un proxy de confianza o configure HTTPS en Kestrel.

## Operaciones

| Método y ruta | Resultado |
| --- | --- |
| POST `/v1/documents/generate` | Genera un XML borrador con CDC. Usa datos del emisor perteneciente al contribuyente seleccionado |
| POST `/v1/documents/validate` | Interpreta el XML y muestra los controles de XSD, CDC, fiscalidad y firma |
| POST `/v1/documents/sign` | Genera, firma y agrega el QR con la configuración del contribuyente |
| POST `/v1/documents/import` | Conserva el XML firmado y validado si el contribuyente figura como emisor o receptor |
| POST `/v1/documents/issue` | Firma y encola una emisión individual. Devuelve HTTP 202 y el identificador de trámite |
| GET `/v1/documents/{cdc}` | Devuelve estado local, XML y protocolo si existe. `?consultarSifen=true` agrega una consulta remota para un documento local |
| GET `/v1/taxpayers/{ruc}` | Consulta en SIFEN el RUC sin DV con el certificado del contribuyente seleccionado |
| POST `/v1/batches` | Encola `{"documentos":[…]}` con 1 a 50 documentos del mismo tipo y emisor |
| GET `/v1/batches/{id}` | Recupera el estado y los resultados por CDC, también para una emisión individual |
| POST `/v1/events/cancellation` | Encola `{"cdc":"…","motivo":"…"}` para un DTE autorizado en esta API |
| POST `/v1/events/invalidation` | Encola `timbrado`, `establecimiento`, `puntoExpedicion`, `desde`, `hasta`, `tipo` y `motivo` |
| GET `/v1/events/{id}` | Recupera el estado y el protocolo del evento |
| GET `/v1/usage` | Contadores agregados de operaciones del cliente |
| GET `/health` | Disponibilidad del host y conectividad a la base si está configurada |

`/issue`, lotes y eventos requieren `Idempotency-Key`. Reutilice la misma clave y el mismo cuerpo al repetir una petición HTTP. Un intento de envío con resultado incierto entra en reconciliación por consulta, sin reenvío automático. Los lotes se consultan a partir de diez minutos. Los eventos inciertos requieren reconciliación operativa. Tras el máximo de 12 consultas, un documento sin resultado terminal queda como `Incierto`. La reserva de numeración persiste en este MVP, incluidos los rechazos. Consulte [el estado del proyecto](STATO_ATTUALE_PROGETTO.md) para los límites de esta primera versión.

## Acceso técnico al VPS

Abra un túnel con la cuenta y la llave SSH autorizadas del VPS. Sustituya `usuario@vps-autorizado` por el destino y mantenga la escucha local en loopback.

```sh
ssh -N -T -o ExitOnForwardFailure=yes -o StrictHostKeyChecking=yes -L 127.0.0.1:55196:127.0.0.1:5196 usuario@vps-autorizado
```

Con el túnel abierto, use [health](http://127.0.0.1:55196/health) y [Swagger](http://127.0.0.1:55196/swagger). La URL base para el cliente C# es `http://127.0.0.1:55196/` y el contribuyente sintético es `80000000`. En el perfil Windows que recibió la credencial, cárguela en memoria con `Import-Clixml (Join-Path $env:LOCALAPPDATA 'SifenAPI/pruebas.credential.clixml')` y use `.GetNetworkCredential().Password` para pasársela al cliente. Use el proveedor de secretos de Tributa si prueba desde otro entorno autorizado. El despliegue actual admite generación y validación sintéticas con transmisión SIFEN desactivada. [Detalle del despliegue y rollback](STATO_ATTUALE_PROGETTO.md#fase-5b--publicación-y-despliegue)

## Perfil fiscal y verificación

El perfil de generación incluye factura nacional B2B con RUC y B2C nominativa con cédula paraguaya o pasaporte, venta de bienes o servicios, efectivo y crédito a plazo, IVA 5/10%, parcial, exento y exonerado. Incluye PYG, USD y EUR, cambio global y por ítem, ajustes unitarios y descuento global porcentual. Las notas de crédito y débito tienen soporte local inicial con un CDC asociado. Los subconjuntos y combinaciones ensayados constan en el estado del proyecto.

El resultado `schema` usa los XSD oficiales publicados. `profileSchema` informa el perfil local, incluido el control de borradores sin firma ni QR. La NT‑010 elimina `dSisFact`. El XSD publicado lo exige. `Nt010` aplica la nota y `PaqueteXsd` reproduce el paquete publicado. La comprobación local de firma verifica el certificado incluido y la integridad del DE. Cadena de confianza, revocación y autorización DNIT se informan por separado. [Documentación técnica DNIT](https://www.dnit.gov.py/web/e-kuatia/documentacion-tecnica) · [NT‑010](https://www.dnit.gov.py/documents/20123/388810/NT_E_KUATIA_010_MT_V150.pdf/d64a693b-6c63-86e1-ec6a-d4fe5ec4eeea)

## Consumo desde Tributa

[SifenClient.cs](examples/SifenClient.cs) es un cliente BCL que puede incorporarse al consumidor. Construya `HttpClient` con la URL base de esta API y un slash final. Asigne la credencial en el entorno de Tributa e invoque `GenerarAsync` o `EmitirAsync` desde la integración. Consulte `SifenReply.Status` y `Content` para conservar los errores de validación, el CDC y el protocolo. Use `ImportarAsync` con los bytes de un XML recibido.

```csharp
var client = new SifenClient(httpClient, apiKey, ruc);
var result = await client.GenerarAsync(factura);
if (result.Success)
{
    var cdc = result.Content.GetProperty("cdc").GetString();
    var xml = result.Content.GetProperty("xml").GetString();
}
```

## Pruebas

`dotnet test` ejecuta las pruebas xUnit offline. Para añadir el recorrido HTTP + PostgreSQL + SIFEN simulado, defina `SIFEN_TEST_POSTGRES` con una conexión de prueba facultada para crear y eliminar una base temporal. El ensayo usa un certificado efímero y un transporte simulado.

## Piloto de homologación

Use una base PostgreSQL dedicada al piloto y los datos de pruebas que correspondan al contribuyente habilitado. Verifique el certificado cualificado P12/PFX con clave privada para firma y mTLS, el CSC de pruebas, el timbrado vigente, el establecimiento, el punto de expedición y las numeraciones libres. Use los datos registrados del emisor y del receptor de prueba. En la descripción del primer ítem, la guía indica «DOCUMENTO ELECTRÓNICO SIN VALOR COMERCIAL NI FISCAL - GENERADO EN AMBIENTE DE PRUEBA». [Guía de pruebas DNIT, apartado 2](https://www.dnit.gov.py/documents/20123/424160/Guia%2Bde%2BPruebas%2Bpara%2Be-kuatia.pdf/715a15bf-d866-afe3-49e2-c10e05242c95?t=1770659877488#page=4)

### Arranque seguro

Desde la raíz, en una sesión dedicada de PowerShell 7. El ejemplo recibe los secretos de forma interactiva y los deja en el entorno de esa sesión y su proceso hijo. Use la API Key local asignada a Tributa o una clave nueva aleatoria de alta entropía, y entréguela por el canal de secretos del entorno de pruebas.

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ConnectionStrings__Sifen = Read-Host 'Conexión PostgreSQL del piloto' -MaskInput
$env:Sifen__CrearBase = 'true' # Primer arranque en una base dedicada vacía
$env:Sifen__Transmitir = 'false'
$env:Sifen__PermitirProduccion = 'false'
$env:Sifen__Clientes__0__Id = 'tributa-homologacion'
$clave = Read-Host 'API Key local del piloto' -MaskInput
$env:Sifen__Clientes__0__ApiKeySha256 = [Convert]::ToHexString(
    [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($clave)))

$p = 'Sifen__Clientes__0__Contribuyentes__0__'
[Environment]::SetEnvironmentVariable($p + 'Ruc', (Read-Host 'RUC sin DV'))
[Environment]::SetEnvironmentVariable($p + 'Dv', (Read-Host 'DV'))
[Environment]::SetEnvironmentVariable($p + 'Ambiente', 'Pruebas')
[Environment]::SetEnvironmentVariable($p + 'Perfil', 'PaqueteXsd')
[Environment]::SetEnvironmentVariable($p + 'Pfx', (Read-Host 'Ruta absoluta al P12/PFX'))
[Environment]::SetEnvironmentVariable($p + 'PfxPassword', (Read-Host 'Contraseña P12/PFX' -MaskInput))
[Environment]::SetEnvironmentVariable($p + 'CscId', (Read-Host 'Identificador CSC de pruebas'))
[Environment]::SetEnvironmentVariable($p + 'Csc', (Read-Host 'CSC de pruebas' -MaskInput))
[Environment]::SetEnvironmentVariable($p + 'Transmitir', 'false')
dotnet run --project SifenAPI.Web --no-launch-profile -- --urls http://127.0.0.1:5180
```

1. Compruebe [health](http://127.0.0.1:5180/health) con `persistencia: Disponible` y abra [Swagger](http://127.0.0.1:5180/swagger). Use **Authorize** y el RUC del emisor en `X-Contribuyente`.
2. Para preparar la primera factura, copie [factura.json](examples/factura.json), sustituya todos los datos sintéticos de emisor, receptor y timbrado, asigne la primera numeración libre, use fecha y hora civil actuales de Paraguay y quite el `codigoSeguridad` sintético. Indique `"perfil":"PaqueteXsd"` y mantenga un único ítem de cantidad 1, precio PYG 110 e IVA 10 %. Verifique que distrito y ciudad correspondan al RUC. Los XSD descargados para la fase 5B incluyen el límite de 80 caracteres para sus descripciones. [Guía de pruebas DNIT](https://www.dnit.gov.py/documents/20123/424160/Guia%2Bde%2BPruebas%2Bpara%2Be-kuatia.pdf/715a15bf-d866-afe3-49e2-c10e05242c95?t=1770659877488) · [NT‑028](https://www.dnit.gov.py/documents/20123/420595/NT_E_KUATIA_028_MT_V150.pdf/7f591bc6-6c18-4dde-bd80-bd400a0b14d9?t=1797598167741)
3. Ejecute `POST /v1/documents/sign` con ese JSON. Verifique firma y XSD local, y que el QR lleve a `/consultas-test/qr`. La firma previa tiene su propio CDC si se omitió `codigoSeguridad`. Tome como evidencia del envío el CDC y el XML firmado guardados por `/issue`.
4. Detenga el host con Ctrl+C y habilite la transmisión desde la misma sesión con los comandos siguientes. Mantenga `Ambiente=Pruebas` y `Sifen__PermitirProduccion=false`. Cierre la sesión dedicada al terminar y mantenga el PFX fuera del repositorio con acceso restringido.

```powershell
$env:Sifen__CrearBase = 'false'
$env:Sifen__Transmitir = 'true'
[Environment]::SetEnvironmentVariable($p + 'Transmitir', 'true')
dotnet run --project SifenAPI.Web --no-launch-profile -- --urls http://127.0.0.1:5180
```

### Primera factura y casos siguientes

Envíe primero el caso A a `POST /v1/documents/issue` con una `Idempotency-Key` inédita, por ejemplo `hom-fe10-0001`. Guarde el ID de trámite, el CDC en la respuesta HTTP 202 y el encabezado `Location`. Consulte esa ubicación con la misma credencial. La prueba da una respuesta real verificable cuando recupera el SOAP de recepción o de consulta y confirma que corresponde al trámite y al CDC. Para continuar con la nota o la cancelación necesita un DTE autorizado con protocolo.

Reserve las numeraciones de A, A2, B–F y ambos documentos de H antes de enviarlos. Los cambios se aplican a la factura base de la fase 5. Códigos de ítem distintos cuando haya varias líneas. Los importes de referencia usan PYG.

| Caso | Preparación | Resultado a comprobar en homologación |
| --- | --- | --- |
| **A. Contado IVA 10 %** | Pago al contado por omisión. Precio 110, `afectacionIva=1`, `tasaIva=10`, `proporcionIva=100`. Perfil `PaqueteXsd`. | Neto 110, base 100, IVA 10. Respuesta SOAP, código, estado y protocolo cuando esté autorizado. |
| **A2. Contraste `dSisFact`** | Tras resolver A, cierre el host, cambie el perfil del contribuyente y del JSON a `Nt010`, reinicie con la misma base y use otro número y otra clave. Mantenga igual la operación fiscal. | En A se envía `dSisFact=1`. En A2 el campo está ausente. Registre XML, CDC y respuesta real de ambos antes de decidir el perfil operativo. |
| **B. IVA 5 %** | Precio 105, `afectacionIva=1`, `tasaIva=5`, `proporcionIva=100`. | Neto 105, base 100, IVA 5. |
| **C. IVA parcial** | Precio 105, `afectacionIva=4`, `tasaIva=10`, `proporcionIva=50`. | Base gravada 50, IVA 5, base exenta 50, total 105. |
| **D. IVA mixto** | Tres líneas. Una como A, otra como B y otra de precio 21 con `afectacionIva=3`, tasa y proporción en cero. | Total 236, IVA total 15 y subtotal exento 21. |
| **E. Crédito** | Caso A con `plazoCredito: "30 días"` y número nuevo. | Condición crédito a plazo y total 110. Reserve este DTE autorizado para el caso G. |
| **F. Nota de crédito** | `tipo: "NotaCredito"`, `motivoNota: 1`, `cdcAsociado` de A autorizado y numeración libre de nota. Use los mismos datos de contraparte y un ítem por el ajuste que se prueba. | Nota autorizada con su CDC y protocolo propios y vínculo con A. |
| **G. Cancelación** | `POST /v1/events/cancellation` con el CDC autorizado de E, un motivo y otra clave. Ejecute dentro de los plazos aplicables. | Consulte `/v1/events/{id}` para el protocolo del evento y el documento para `estadoEvento`. |
| **H. Lote** | `POST /v1/batches` con dos facturas nuevas del mismo emisor y tipo en `documentos`, una como A y otra como B. | Compruebe el protocolo de lote y los estados/protocolos por CDC en `/v1/batches/{id}`. La primera consulta remota del worker se programa pasados diez minutos. |

La nota y el lote de control usan un perfil con el que se haya autorizado una factura en A o A2. Si A queda incierto, resuélvalo antes de usar una segunda numeración para la comparación. [NT‑010, apartado 1.1](https://www.dnit.gov.py/documents/20123/420595/NT_E_KUATIA_010_MT_V150.pdf/d64a693b-6c63-86e1-ec6a-d4fe5ec4eeea?t=1687364547196) · [Guía de envío DNIT](https://www.dnit.gov.py/documents/20123/420592/Gu%C3%ADa%2Bde%2BMejores%2BPr%C3%A1cticas%2Bpara%2Bla%2BGesti%C3%B3n%2Bdel%2BEnv%C3%ADo%2Bde%2BDE.pdf/38fe5830-98c0-2241-9895-671f86f1225f?t=1729866823709#page=6)

### Reconciliación y evidencia

- **Respuesta HTTP perdida al llamar a la API.** Repita exclusivamente el mismo cuerpo con la misma `Idempotency-Key` para recuperar el trámite. Si ya tiene el ID o CDC, use las consultas GET. Ante 409, compruebe la clave y la numeración reservadas.
- **Envío remoto incierto.** Identifique el trámite por `/v1/batches/{id}` o `/v1/events/{id}` y el documento por CDC. `Enviando`, `Recibido` e `Incierto` requieren seguimiento. El worker consulta los documentos pendientes sin reenviarlos y agota sus consultas automáticas a los 12 intentos. Si queda incierto, conserve la reserva. Use `GET /v1/documents/{cdc}?consultarSifen=true` para obtener el SOAP crudo y coteje el CDC y el protocolo. Esta consulta manual no cambia el estado en PostgreSQL. Si el lote perdió su protocolo, use la consulta por CDC de la guía DNIT o escale a soporte. Para un evento incierto, verifique el evento del DTE en homologación o con soporte. La ausencia de confirmación no habilita otro envío para la misma operación. [Guía de envío DNIT, gestión de lotes](https://www.dnit.gov.py/documents/20123/420592/Gu%C3%ADa%2Bde%2BMejores%2BPr%C3%A1cticas%2Bpara%2Bla%2BGesti%C3%B3n%2Bdel%2BEnv%C3%ADo%2Bde%2BDE.pdf/38fe5830-98c0-2241-9895-671f86f1225f?t=1729866823709#page=6)
- **Evidencia por caso.** Registre hora, ambiente, perfil, número, ID de trámite, CDC, XML firmado original tal como fue almacenado, SOAP de recepción o consulta, código, estado y protocolo disponible. Para un lote registre el protocolo del lote y el protocolo por CDC. Para un evento guarde su XML firmado y el CDC objetivo. Use un directorio privado del piloto, fuera del repositorio. Exporte datos del trámite y excluya claves, CSC, PFX, contraseñas, cadenas de conexión y cabeceras de autenticación. El worker conserva el SOAP interpretado de recepción y la última respuesta de consulta. Si una respuesta HTTP falla o el SOAP no se puede interpretar, conserve el estado incierto y recupere evidencia mediante una consulta. Un campo SOAP vacío no demuestra rechazo.
- **Separación de comprobaciones.** `signature=Valid` comprueba la firma y la integridad del XML con el certificado incluido. `certificateChain` y `revocation` describen verificaciones distintas. `externalStatus` en la validación local no sustituye al código de autorización y protocolo de la respuesta DNIT.

Los campos SOAP del worker y el XML del evento se exportan con una consulta de solo lectura sobre PostgreSQL. Sustituya los tres parámetros por los identificadores del trámite. `documento_xml` contiene el XML de factura o nota y `evento_xml` el XML de evento cuando corresponda. La evidencia del estado incierto debe conservar los valores nulos tal como quedaron registrados.

```sql
SELECT t."Id", t."Environment", t."Kind", t."State", t."ResponseCode",
       t."Protocol", t."TargetCdc", t."Payload" AS evento_xml,
       t."SubmissionResponse", t."ConsultationResponse",
       d."Cdc", d."State" AS estado_documento, d."ResponseCode" AS codigo_documento,
       d."Protocol" AS protocolo_documento, d."Xml" AS documento_xml
FROM "Submissions" AS t
LEFT JOIN "Documents" AS d ON d."SubmissionId" = t."Id"
  AND d."Client" = t."Client" AND d."Taxpayer" = t."Taxpayer"
  AND d."Environment" = t."Environment"
WHERE t."Environment" = 'Pruebas' AND t."Id" = :id
  AND t."Client" = :'cliente' AND t."Taxpayer" = :'ruc'
ORDER BY d."Cdc";
```

En la sintaxis anterior, `psql` recibe `-v id=...`, `-v cliente=...` y `-v ruc=...`. Use un acceso autorizado de solo lectura. Guarde también como fichero separado la respuesta de cualquier consulta manual.

### Integración mínima desde Tributa

En una instancia de prueba, configure la URL con slash final, la API Key por el proveedor de secretos y el RUC de pruebas. Si Tributa está en el mismo host, puede usar la URL de localhost. Para acceso remoto, use el canal HTTPS autorizado del entorno de pruebas. Incorpore [SifenClient.cs](examples/SifenClient.cs) a un consumidor de prueba de Tributa y ejecute `GenerarAsync` primero. Después de A, invoque `ConsultarAsync(cdc)` desde Tributa y coteje XML, estado y protocolo con la evidencia de A. Si el caso A se va a emitir desde Tributa, use `EmitirAsync` una sola vez con su clave reservada y siga el ID con `ConsultarTramiteAsync`. Use otro número libre si la emisión desde Tributa es un caso posterior.
