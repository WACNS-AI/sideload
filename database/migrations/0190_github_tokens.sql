-- GitHub API tokens used for fetches of api.github.com, managed from the admin panel. TokenCiphertext is encrypted with
-- ASP.NET Core Data Protection (purpose Sideload.GitHubToken.v1, key ring {Storage:Root}/keys); Hint is its last four
-- characters. The Check columns hold the last check made against GitHub.
CREATE TABLE GitHubTokens (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Name VARCHAR(100) NOT NULL,
  TokenCiphertext VARBINARY(1024) NOT NULL,
  Hint VARCHAR(8) NOT NULL,
  CheckOk TINYINT(1) NOT NULL,
  CheckMessage VARCHAR(200) NOT NULL,
  CheckedAt DATETIME(6) NOT NULL,
  CreatedAt DATETIME(6) NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
