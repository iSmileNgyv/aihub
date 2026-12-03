FROM eclipse-temurin:21-jdk-jammy AS dependencies
COPY . /src/
WORKDIR /src/frontend
RUN apt-get update && apt-get install -y --no-install-recommends maven unzip curl && rm -rf /var/lib/apt/lists/*
FROM dependencies AS build
RUN if [ -f build.gradle ] || [ -f build.gradle.kts ]; then if [ -f gradlew ]; then gradle='sh ./gradlew'; else curl -fsSL https://services.gradle.org/distributions/gradle-8.14.3-bin.zip -o /tmp/gradle.zip && unzip -q /tmp/gradle.zip -d /opt; gradle=/opt/gradle-8.14.3/bin/gradle; fi; $gradle --no-daemon bootJar || exit; set -- build/libs/*.jar; else if [ -f mvnw ]; then mvn='sh ./mvnw'; else mvn=mvn; fi; $mvn -B -DskipTests package spring-boot:repackage || exit; set -- target/*.jar; fi; for jar in "$@"; do if jar tf "$jar" | grep -q '^BOOT-INF/'; then cp "$jar" /app.jar && exit 0; fi; done; echo 'No executable Spring Boot jar was produced' >&2; exit 1
FROM eclipse-temurin:21-jre-alpine
COPY --from=build /app.jar /app.jar
USER 65532
ENTRYPOINT ["java", "-XX:MaxRAMPercentage=65", "-Xmx384m", "-jar", "/app.jar"]
