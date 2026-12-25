CREATE USER 'mysqltest'@'%' IDENTIFIED BY 'test'; GRANT ALL ON *.* TO mysqltest WITH GRANT OPTION;
CREATE USER 'no_password'@'%';
CREATE USER 'ssltest'@'%' IDENTIFIED BY 'test' /*!50706 REQUIRE SSL */; GRANT ALL PRIVILEGES ON *.* TO 'ssltest'@'%' WITH GRANT OPTION;
SET GLOBAL max_allowed_packet=104857600;
CREATE SCHEMA conformance COLLATE utf8mb4_bin;
