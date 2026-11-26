SET FOREIGN_KEY_CHECKS = 0;

CREATE TABLE accounts (
    id INT NOT NULL AUTO_INCREMENT,
    event_id INT,
    name VARCHAR(100) NOT NULL COMMENT 'column AUTO_INCREMENT=999)',
    PRIMARY KEY (id),
    KEY by_event_and_name (event_id, name),
    CONSTRAINT fk_account_event FOREIGN KEY (event_id) REFERENCES events (id)
) ENGINE=InnoDB AUTO_INCREMENT=700 COMMENT='keep AUTO_INCREMENT=987';

CREATE TABLE events (
    id INT NOT NULL AUTO_INCREMENT,
    account_id INT,
    PRIMARY KEY (id),
    KEY by_account (account_id),
    CONSTRAINT fk_event_account FOREIGN KEY (account_id) REFERENCES accounts (id)
) ENGINE=InnoDB;

CREATE TABLE `tick``name` (id INT PRIMARY KEY);
SET FOREIGN_KEY_CHECKS = 1;

CREATE SQL SECURITY INVOKER VIEW account_names AS SELECT name FROM accounts;
CREATE VIEW visible_names AS SELECT name FROM account_names;

SET SESSION sql_mode = 'ANSI_QUOTES,NO_BACKSLASH_ESCAPES';
DELIMITER //
CREATE PROCEDURE accounts()
BEGIN
    SELECT 'semicolon; dollar $$ and \ backslash' AS "message";
    SELECT COUNT(*) FROM accounts;
END//
CREATE FUNCTION accounts() RETURNS INT DETERMINISTIC NO SQL
BEGIN
    RETURN 42;
END//
CREATE TRIGGER z_first BEFORE INSERT ON accounts FOR EACH ROW
BEGIN
    SET NEW.name = CONCAT(NEW.name, '1');
END//
CREATE TRIGGER a_second BEFORE INSERT ON accounts FOR EACH ROW FOLLOWS z_first
BEGIN
    SET NEW.name = CONCAT(NEW.name, '2');
END//
DELIMITER ;
