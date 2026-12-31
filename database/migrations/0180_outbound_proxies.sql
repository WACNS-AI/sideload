-- Outbound proxies for upstream fetches, managed from the admin panel. Scheme, host and port are plain so an owner can
-- tell entries apart. LoginCiphertext holds the whole proxy address with its user name and password, encrypted with
-- ASP.NET Core Data Protection (purpose Sideload.OutboundProxy.v1, key ring {Storage:Root}/keys); it is null for a
-- proxy without a login. The Check columns hold the last check made through the proxy.
CREATE TABLE OutboundProxies (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Scheme VARCHAR(8) NOT NULL,
  Host VARCHAR(253) NOT NULL,
  Port INT NOT NULL,
  LoginCiphertext VARBINARY(2048) NULL,
  CheckOk TINYINT(1) NULL,
  CheckMessage VARCHAR(200) NULL,
  CheckLatencyMs INT NULL,
  CheckedAt DATETIME(6) NULL,
  CreatedAt DATETIME(6) NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
