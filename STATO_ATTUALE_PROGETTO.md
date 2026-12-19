# Estado actual del proyecto Sifen API

**Fase 5.** El MVP pasó las pruebas locales para iniciar la homologación. La primera transmisión y la prueba desde una instancia de Tributa están pendientes de credenciales y datos de pruebas. [Procedimiento y casos de homologación](README.md#piloto-de-homologación)

## Fase 5 · Preparación y resultados

**Impedimento para la primera respuesta:** no se detectó configuración SifenAPI de homologación en las variables del proceso, en User Secrets ni en los archivos de configuración del workspace. Falta proveer la configuración del contribuyente de pruebas, su P12/PFX y contraseña, ID y CSC de pruebas, timbrado y numeración libre, y los datos de emisor y receptor del caso A. La conectividad mTLS con certificado habilitado se verificará al iniciar el piloto.

**Arranque local:** build Release con cero errores y advertencias. Kestrel arrancó en localhost con PostgreSQL 18.6. `/health` informó persistencia disponible y Swagger UI y OpenAPI respondieron 200. La falta de API Key dio 401, un contribuyente ajeno dio 403 y `/issue` dio 503 con transmisión desactivada. Con un certificado efímero se verificó firma local y se recuperó el XML original de PostgreSQL sin cambios tras importarlo.

| Caso | CDC sintético del ensayo local | Resultado offline |
| --- | --- | --- |
| A, paquete XSD | `01800000005001001000010122026121310000000013` | Firma válida, XSD oficial válido, `dSisFact=1`, XML original recuperado íntegro. El ensayo adicional de contado dio total 110 e IVA 10. |
| A2, NT010 | `01800000005001001000010222026121310000000013` | Firma y XSD de perfil válidos, `dSisFact` ausente, XSD oficial inválido por esa diferencia, XML original recuperado íntegro. |
| B, IVA 5 % | `01800000005001001000010422026121310000000013` | Firma válida, total 105 e IVA 5. |
| C, IVA parcial | `01800000005001001000010522026121310000000013` | Firma válida, total 105 e IVA 5. |
| D, IVA mixto | `01800000005001001000010622026121310000000013` | Firma válida, total 236 e IVA 15. |
| E, crédito | `01800000005001001000010722026121310000000013` | Firma válida, total 110, IVA 10 y plazo de 30 días presente. |
| F, nota de crédito | `05800000005001001000010822026121310000000012` | Firma válida y vínculo al CDC sintético de A. La relación con un DTE autorizado se ensayará en homologación. |
| G, cancelación | CDC de factura generado en la suite de integración | El SIFEN simulado devuelve protocolo de evento y el documento pasa a `estadoEvento: Cancelado`. |
| H, lote | Dos CDC generados en la suite de integración | Recepción simulada y consulta tras diez minutos del reloj de prueba. Se recupera un resultado autorizado y otro rechazado. |

La suite existente registró **9 pruebas aprobadas** con PostgreSQL. Incluye dos peticiones concurrentes con la misma clave, pérdida simulada de la respuesta del primer envío, un solo intento de emisión y recuperación por CDC del protocolo simulado. Los resultados de firma en el host local indicaron `certificateChain: NotConfirmed`, `revocation: NotChecked` y `externalStatus: NotConfirmed`. Los CDC de esta tabla corresponden a datos ficticios. La columna de respuesta y protocolo DNIT del registro real se completará tras la transmisión. La consulta SQL de evidencia y las columnas del esquema se verificaron contra PostgreSQL.

**Decisiones de arranque:** primera factura de contado al 10 % con `PaqueteXsd` como perfil inicial del piloto, por ser el que supera el XSD publicado que incorpora el MVP. Ensayo por separado de `Nt010` con otra numeración y clave tras resolver el primer caso. Se revisó la NT‑028 vigente en pruebas. Amplía a 80 caracteres determinadas descripciones geográficas y exige cotejar con el RUC las del emisor. El XSD local limita a 30 las de ciudad y distrito del emisor, por lo que un contribuyente cuyos datos superen ese límite necesita un establecimiento compatible o confirmación del esquema vigente antes del pase previo. [NT‑010](https://www.dnit.gov.py/documents/20123/420595/NT_E_KUATIA_010_MT_V150.pdf/d64a693b-6c63-86e1-ec6a-d4fe5ec4eeea?t=1687364547196) · [NT‑028](https://www.dnit.gov.py/documents/20123/420595/NT_E_KUATIA_028_MT_V150.pdf/7f591bc6-6c18-4dde-bd80-bd400a0b14d9?t=1797598167741)

**Reconciliación:** se documentó la recuperación con la misma clave tras pérdida de la respuesta HTTP, la consulta remota por CDC, los límites de consulta del worker y el escalamiento cuando el estado no se resuelve. La consulta manual conserva la evidencia remota por separado del estado local. En caso de fallo HTTP o SOAP no interpretable, el worker conserva `Incierto` y el cuerpo de esa respuesta puede quedar ausente. Los XML y SOAP se exportan en modo lectura por trámite y ambiente. [Procedimiento de reconciliación y evidencia](README.md#reconciliación-y-evidencia)

**Paso pendiente en Tributa:** consumo desde una instancia de pruebas con su credencial y contribuyente de homologación. El cliente existente fue ejercitado en la suite HTTP y el [procedimiento de integración](README.md#integración-mínima-desde-tributa) indica cómo consultar desde Tributa el primer CDC y cotejarlo con el protocolo.

## Plan y resultados de las fases anteriores

| Fase | Entrega y verificación | Pendiente |
| --- | --- | --- |
| 0 · Referencias | Cuatro repositorios descargados con historial en `.references/`, fuera de la solución. Inventario de código, dependencias, licencias, esquemas, pruebas y ejemplos. Revisión de iMatch, HR ProTools y Tributa. | Ampliar el contraste diferencial ejecutable con las suites PHP y Java. |
| 1 · Motor | JSON a XML v150, CDC/RUC, cálculos con `decimal`, validación local y conservación del XML en importación. Swagger y problemas HTTP. Pruebas xUnit de factura, notas, IVA, ajustes, cambio y estructura. Comparación ejecutada con TIPS y el CDC sintético de Tributa. | Ampliar cobertura a combinaciones fiscales y catálogos fuera del perfil inicial. |
| 2 · Firma y comunicación | P12/PFX, XMLDSig, QR, SOAP 1.2 con mTLS, interpretación de envío/consulta, estado remoto y protocolo. Firma RSA efímera verificada contra ambos perfiles y prueba de alteración. | Ejecutar y documentar la prueba real contra SIFEN, incluido el perfil de `dSisFact` reconocido por ese ambiente. |
| 3 · Servicio independiente | EF Core y PostgreSQL, claves API y contribuyentes, aislamiento por cliente/RUC/ambiente, auditoría, uso, control de duplicados, consulta tras pérdida de respuesta, lotes y eventos. Prueba HTTP con PostgreSQL 18.6 y respuestas SOAP simuladas de emisión, recuperación, lote, cancelación e inutilización. | Operar la reconciliación de estados inciertos agotados y de rechazos antes de habilitar un proceso de corrección/reemisión. |
| 4 · Consumo | Cliente C# BCL en [examples/SifenClient.cs](examples/SifenClient.cs) probado como consumidor HTTP representativo de Tributa. El código de Tributa sirve de referencia de dominio y sus proyectos quedan fuera de la solución. | Ejecutar la demo desde una instancia de Tributa con datos y credenciales del piloto. |

## Repositorios y componentes evaluados

| Fuente | Revisión | Licencia y dependencias | Código, documentación y pruebas examinados |
| --- | --- | --- | --- |
| [PKuatia](https://github.com/IonysDev/pkuatia/tree/81c964184a5a9f1650b2b17a1668c9501f65fc4f) | `81c964184a5a9f1650b2b17a1668c9501f65fc4f`, `v0.3.1`, 489 archivos versionados | MIT. PHP 8.1+, SOAP, DOM, OpenSSL, ZIP, BCMath, xmlseclibs y PHPUnit en desarrollo. | Referencia principal. Helpers CDC/RUC/QR/firma, reglas de ítems y totales, modelos DE, solicitudes y respuestas SOAP, catálogo de esquemas y pruebas unitarias, de contrato y homologación documentada. |
| [rshk-jsifenlib](https://github.com/roshkadev/rshk-jsifenlib/tree/bbdf828fec529a33316c426e1215b1f7aac9a4af) | `bbdf828fec529a33316c426e1215b1f7aac9a4af`, describe `v0.2.4-6-gbbdf828`, 242 archivos | MIT en español. Java 8, Gradle, JUnit y Hamcrest para pruebas. | Modelos DE, `TgTotSub`, `RedondeoUtil`, ejemplos XML, paquetes históricos de XSD y WSDL SOAP 1.2. |
| [TIPS xmlgen](https://github.com/TIPS-SA/facturacionelectronicapy-xmlgen/tree/bde127b1dce9b281e8f28a5854cc6248db18fa08) | `bde127b1dce9b281e8f28a5854cc6248db18fa08`, paquete `1.0.283`, 26 archivos | MIT. TypeScript/Node, xml2js, copyfiles; paquete de prueba con dependencias y servidor externos. | Entrada JSON, algoritmos CDC, cálculo de ítems y subtotales, eventos, fixture mínima y código de pruebas HTTP. Comparación directa sobre los módulos compilados con datos ficticios propios. |
| [ekuat-ia](https://github.com/abiliomp/ekuat-ia/tree/7aecbe58ec49a86960c702004fd49165dcc318c3) | `7aecbe58ec49a86960c702004fd49165dcc318c3`, sin versión publicada en la revisión, 258 archivos | Sin licencia general localizada en esa revisión. Corpus técnico con ejemplos y esquemas, sin paquete de ejecución del producto. | Manual, notas y matrices, capítulo de CDC/firma/QR, XSD de origen y copias preparadas para ejecución local, servicios, eventos y catálogo de respuestas. Uso como índice de investigación, sin incorporación de sus textos o fixtures. Los XSD de eventos se descargaron del servidor oficial. |
| Tributa | Checkout local `73b1a18` | Código local autorizado como referencia | `SifenContracts`, `SifenDocumentValidator`, `SifenFiscalAdapter`, `RucIdentifier`, fixtures sintéticas y documentación 4A/4B/4B.1. Adaptados modelo, parser, alcance de firma, XSD y aritmética. |
| iMatch y HR ProTools | Checkouts locales `af00ccc` y `c673eb1` | Código local autorizado como referencia | Configuración ASP.NET y Npgsql, servicios de background, segregación de contribuyentes, manejo de secretos, auditoría y plan por fases con evidencia. Para el MVP se usan claves API y claves compuestas en PostgreSQL. SMTP queda fuera de este flujo. |

## Matriz fiscal y de interoperabilidad

| Componente | Referencias, divergencias y decisión | Evidencia o límite |
| --- | --- | --- |
| CDC y RUC/DV | PKuatia y TIPS cruzan tipo, RUC, numeración, emisión y fecha. El XSD admite sufijo A-D en una posición, incorporado al cálculo módulo 11. Tributa aporta el control de componentes del XML leído. | CDC de factura sintética coincide con Tributa y TIPS. DV formal independiente del registro DNIT. |
| IVA 5%, 10%, parcial, exento y exonerado | NT‑013, PKuatia, TIPS y Tributa. Cálculo por ítem y acumulación por categoría. Los subtotales exento y exonerado se contrastan individualmente. | Diferencial TIPS para cinco ítems sintéticos. Coinciden bases, IVA y base exenta. xUnit comprueba el total de una factura mixta, con las categorías separadas. |
| Descuentos y anticipos | NT‑001 y PKuatia con reducciones unitarias y descuento global porcentual. En TIPS intervienen opciones de precisión y redondeo dependientes de moneda. | Prueba de los cuatro componentes de reducción. Los subtotales se reconcilian con sus cantidades y categorías. |
| Cambio y redondeo | NT‑008 y adaptación de Tributa para cambio por ítem, con cambio global de MT150/PKuatia. Java tiene una política propia de aplicación del redondeo. PKuatia acepta tolerancias por regla. | XML global y por ítem contrastados en xUnit. El perfil local aplica ocho decimales con redondeo decimal de punto medio y comprueba bases de forma estricta. Redondeo declarado con dos tasas o combinado con cambio por ítem queda fuera del perfil admitido. |
| Firma y QR | Verificador de Tributa y estructura/algoritmos de PKuatia, contrastados con NT‑016 y MT150. Firma mediante API estándar de .NET. QR por ambiente, con SHA‑256 y CSC propio. | PFX efímero, comprobación XMLDSig, alteración rechazada. Cadena y revocación del certificado del XML pendientes de verificación externa. |
| XSD y `dSisFact` | NT‑010 §1.1 elimina el campo. `DE_v150.xsd` publicado lo exige, SHA‑256 `83435e6aa50c36956e14ca3447a76c5eb551b26c75380b0314037f4b27561cb0`. PKuatia y TIPS aún lo generan. | Los XSD de origen permanecen intactos. El servicio expone el resultado oficial y el de un perfil local separado. `Nt010` es el valor inicial. `PaqueteXsd` exige el campo. Ambas firmas se verifican offline. |
| SOAP y protocolos | PKuatia, WSDL Java, Manual Técnico y guía DNIT. Operaciones document/literal, consultas tras pérdida de respuesta y protocolo de lote tratado como cadena. | Recuperación simulada vía CDC, respuesta de lote con dos estados, cancelación e inutilización. La transmisión real es el criterio pendiente. |
| Licencias y esquemas | Atribuciones de implementaciones y procedencia en [TERCEROS.md](TERCEROS.md). Esquemas oficiales en [Schemas/Official](SifenAPI.Core/Schemas/Official). Los ajustes de perfil se aplican en memoria dentro del resolver local. | Revalidar condiciones de redistribución de los XSD DNIT si se empaqueta el producto para distribución comercial. |

## Evidencia de la primera iteración

- Build Release .NET 10 con cero errores y advertencias. La auditoría NuGet de dependencias directas y transitivas quedó sin avisos tras fijar Microsoft.OpenApi 2.12.2. [Aviso de la dependencia actualizada](https://github.com/advisories/GHSA-v5pm-xwqc-g5wc)
- Las pruebas de fase 1 incluyen el CDC sintético `01800000005001001000000122026121310000000016` y XSD separado del borrador.
- Comparación local ejecutada con `.references/diferencial-tips.cjs` sobre la revisión compilada de xmlgen. El CDC coincide. Cinco ítems de prueba, total 336, exento 95, exonerado 55 e IVA 16. Los casos xUnit verifican el mismo detalle en una factura base y otra mixta.
- Suites xUnit, **9 aprobadas**, incluida la integración HTTP con PostgreSQL 18.6, Swagger, API Key, importación byte a byte, separación entre clientes y contribuyentes, idempotencia concurrente, pérdida de respuesta simulada, lote y eventos.
- Fuentes normativas principales. [Manual Técnico v150](https://www.dnit.gov.py/documents/20123/420592/Manual%2BT%C3%A9cnico%2BVersi%C3%B3n%2B150.pdf/e706f7c7-6d93-21d4-b45b-5d22d07b2d22) · [NT‑010](https://www.dnit.gov.py/documents/20123/388810/NT_E_KUATIA_010_MT_V150.pdf/d64a693b-6c63-86e1-ec6a-d4fe5ec4eeea) · [Guía de envío DNIT](https://www.dnit.gov.py/documents/20123/420592/Gu%C3%ADa%2Bde%2BMejores%2BPr%C3%A1cticas%2Bpara%2Bla%2BGesti%C3%B3n%2Bdel%2BEnv%C3%ADo%2Bde%2BDE.pdf/38fe5830-98c0-2241-9895-671f86f1225f)

## Datos necesarios para abrir el piloto

Se requiere un contribuyente habilitado en SIFEN de pruebas, su RUC/DV, P12/PFX con contraseña y clave privada apta para firma y mTLS, identificador y valor de CSC de pruebas, timbrado de pruebas y vigencia, establecimiento, punto de expedición, numeración reservada, identificación comercial y fiscal del emisor y datos de un receptor autorizado para el ensayo. Hace falta acceso al servicio de homologación desde el host que realizará la prueba.

El criterio de cierre es conservar el CDC, el XML enviado, la respuesta DNIT y su protocolo, y poder recuperarlos con la API Key desde un consumidor Tributa de pruebas.
