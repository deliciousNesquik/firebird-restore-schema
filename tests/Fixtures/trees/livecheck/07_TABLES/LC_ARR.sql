CREATE TABLE LC_ARR (
  ID INTEGER NOT NULL,
  A LC_DOM_ARR,
  B LC_DOM_ARR1,
  C INTEGER [1:2]
);

ALTER TABLE LC_ARR ADD PRIMARY KEY (ID);

COMMENT ON TABLE LC_ARR IS 'array columns: two through a domain, one declared in line';

COMMENT ON COLUMN LC_ARR.C IS 'an array with no domain of its own';
